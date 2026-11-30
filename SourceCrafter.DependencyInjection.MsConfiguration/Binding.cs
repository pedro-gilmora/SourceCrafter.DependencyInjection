using Microsoft.CodeAnalysis;

using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Containers.Configuration;

/// <summary>
/// Enlace de <c>[JsonSetting]</c> generado (sin reflexion, seguro con recorte y Native AOT) para las formas habituales: clases con
/// constructor publico sin parametros y propiedades publicas de escalares (string, bool, numeros, enums, Guid, TimeSpan, fechas, Uri y sus
/// <c>Nullable</c>), objetos anidados, <c>T[]</c> y <c>List&lt;T&gt;</c>. Replica las reglas de <c>ConfigurationBinder.Bind</c>: solo
/// propiedades con getter publico (y setter publico para asignar), un objeto o coleccion solo se toca si su seccion tiene hijos, los arrays
/// se rehacen con lo que ya tenian mas los hijos, las listas se amplian, un elemento que no convierte se salta y un valor escalar que no
/// convierte lanza <c>InvalidOperationException</c> con su ruta. Cualquier otra forma (diccionarios, interfaces, structs propios, setters
/// <c>init</c>, miembros <c>required</c>, constructores con parametros, <c>[TypeConverter]</c>...) deja el setting entero en
/// <c>ConfigurationBinder</c> y da SCDI28.
/// </summary>
internal sealed class BindingWriter(Compilation compilation, INamedTypeSymbol container)
{
    internal const string Prefix = "__scdi_";
    const string IConfiguration = "global::Microsoft.Extensions.Configuration.IConfiguration";

    static readonly SymbolDisplayFormat DeclaredFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    readonly Dictionary<ITypeSymbol, string> _methods = new(SymbolEqualityComparer.Default);
    readonly StringBuilder _code = new();

    /// <summary>Metodos de enlace y el conversor, para el cuerpo del contenedor; vacio si ningun setting los usa.</summary>
    internal string Code => _code.ToString() + (UsesConvert ? ConvertHelper : "");

    bool UsesConvert;

    /// <summary>Nombre del metodo que enlaza <paramref name="type"/>, o null y el motivo si su forma no esta soportada.</summary>
    internal string? Object(ITypeSymbol type, out string? reason)
    {
        // Se planifica entero antes de escribir: una forma no soportada en cualquier nivel no deja metodos a medias.
        HashSet<ITypeSymbol> seen = new(SymbolEqualityComparer.Default);
        if (!Plan(type, seen, out reason)) return null;

        return Write(type);
    }

    /// <summary>Expresion que lee el escalar <paramref name="type"/> de <c>config[path]</c> (default si falta), o null si no es escalar.</summary>
    internal string? Scalar(ITypeSymbol type, string config, string path)
    {
        if (Parse(type, "__p") is not { } parse) return null;

        UsesConvert = true;
        var literal = Literal(path);
        return "(" + config + "[" + literal + "] is { } __v ? " + Prefix + "Convert<" + Declared(type) + ">(__v, " + config + ", " + literal
            + ", static __p => " + parse + ") : default(" + Declared(type) + "))";
    }

    bool Plan(ITypeSymbol type, HashSet<ITypeSymbol> seen, out string? reason)
    {
        reason = null;
        if (_methods.ContainsKey(type) || !seen.Add(type)) return true;

        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: false } named
            || named.SpecialType is not SpecialType.None)
            return Fail(type, "it is not a non-generic, non-abstract class", out reason);

        if (!compilation.IsSymbolAccessibleWithin(named, container))
            return Fail(type, "it is not accessible from the container", out reason);

        if (!named.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public))
            return Fail(type, "it has no public parameterless constructor", out reason);

        if (named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.ComponentModel.TypeConverterAttribute"))
            return Fail(type, "it has a [TypeConverter]", out reason);

        foreach (var (property, _) in Properties(named))
        {
            if (property.IsStatic)
                return Fail(type, $"'{property.Name}' is static", out reason);

            if (property.IsRequired)
                return Fail(type, $"'{property.Name}' is required", out reason);

            if (property.SetMethod is { IsInitOnly: true, DeclaredAccessibility: Accessibility.Public })
                return Fail(type, $"'{property.Name}' is init-only", out reason);

            var shape = Shape(property.Type, out var element);

            switch (shape)
            {
                case Kind.Scalar:
                    break;
                case Kind.Object:
                    if (!Plan(property.Type, seen, out reason)) return false;
                    break;
                case Kind.Array or Kind.List:
                    if (Shape(element!, out _) is Kind.Object) { if (!Plan(element!, seen, out reason)) return false; }
                    else if (Shape(element!, out _) is not Kind.Scalar)
                        return Fail(type, $"'{property.Name}' is a collection of an unsupported element type ({element!.ToDisplayString()})", out reason);
                    break;
                default:
                    return Fail(type, $"'{property.Name}' has an unsupported type ({property.Type.ToDisplayString()})", out reason);
            }
        }

        return true;
    }

    static bool Fail(ITypeSymbol type, string why, out string? reason)
    {
        reason = $"{type.ToDisplayString()}: {why}";
        return false;
    }

    enum Kind { Unsupported, Scalar, Object, Array, List }

    static Kind Shape(ITypeSymbol type, out ITypeSymbol? element)
    {
        element = null;

        if (Parse(type, "v") is not null) return Kind.Scalar;

        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            element = array.ElementType;
            return Kind.Array;
        }

        if (type is INamedTypeSymbol { IsGenericType: true } generic
            && generic.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.List<T>")
        {
            element = generic.TypeArguments[0];
            return Kind.List;
        }

        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None }
            && !type.AllInterfaces.Any(i => i.ToDisplayString() == "System.Collections.IEnumerable")
                ? Kind.Object
                : Kind.Unsupported;
    }

    /// <summary>
    /// Como <c>ConfigurationBinder</c>: las propiedades declaradas de la clase y de sus bases (la mas derivada gana por nombre), con getter
    /// publico y sin parametros; el nombre de la clave sale de <c>[ConfigurationKeyName]</c> si lo lleva.
    /// </summary>
    static IEnumerable<(IPropertySymbol Property, string Key)> Properties(INamedTypeSymbol type)
    {
        HashSet<string> names = [];

        for (var current = type; current is { SpecialType: not SpecialType.System_Object }; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsIndexer || property.GetMethod is not { DeclaredAccessibility: Accessibility.Public } || !names.Add(property.Name)) continue;

                var key = property.GetAttributes()
                    .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Microsoft.Extensions.Configuration.ConfigurationKeyNameAttribute")
                    ?.ConstructorArguments.FirstOrDefault().Value as string;

                yield return (property, key ?? property.Name);
            }
        }
    }

    static bool Settable(IPropertySymbol property) =>
        property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };

    string Write(ITypeSymbol type)
    {
        if (_methods.TryGetValue(type, out var name)) return name;

        name = Prefix + "Bind" + _methods.Count;
        _methods[type] = name;

        StringBuilder body = new();

        int n = 0;
        foreach (var (property, key) in Properties((INamedTypeSymbol)type))
        {
            var member = "__t." + property.Name;
            var literal = Literal(key);
            var settable = Settable(property);

            switch (Shape(property.Type, out var element))
            {
                case Kind.Scalar when settable && property.Type.SpecialType is SpecialType.System_String:
                    body.Append(@"
        if (__c[").Append(literal).Append(@"] is { } __v").Append(n).Append(@") ").Append(member).Append(" = __v").Append(n).Append(';');
                    break;

                case Kind.Scalar when settable:
                    UsesConvert = true;
                    // Como ConfigurationBinder: un resultado null (Nullable o Uri con "") no sobrescribe el valor que ya tenia.
                    body.Append(@"
        if (__c[").Append(literal).Append(@"] is { ").Append(property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } or { Name: "Uri", ContainingNamespace.Name: "System" } ? "Length: > 0 " : "")
                        .Append("} __v").Append(n).Append(@") ").Append(member).Append(" = ").Append(Prefix).Append("Convert<")
                        .Append(Declared(property.Type)).Append(">(__v").Append(n).Append(", __c, ").Append(literal).Append(", static __p => ")
                        .Append(Parse(property.Type, "__p")).Append(");");
                    break;

                case Kind.Object:
                    var nested = Write(property.Type);
                    body.Append(@"
        {
            var __s = __c.GetSection(").Append(literal).Append(@");

            if (global::System.Linq.Enumerable.Any(__s.GetChildren()))
            {");
                    if (settable)
                        body.Append(@"
                var __o = ").Append(member).Append(" ?? new ").Append(New(property.Type)).Append(@"();
                ").Append(nested).Append(@"(__s, __o);
                ").Append(member).Append(" = __o;");
                    else
                        body.Append(@"
                if (").Append(member).Append(@" is { } __o) ").Append(nested).Append("(__s, __o);");
                    body.Append(@"
            }
        }");
                    break;

                case Kind.Array when settable:
                case Kind.List:
                    var array = property.Type is IArrayTypeSymbol;
                    var list = "global::System.Collections.Generic.List<" + Declared(element!) + ">";
                    body.Append(@"
        {
            var __s = __c.GetSection(").Append(literal).Append(@");

            if (global::System.Linq.Enumerable.Any(__s.GetChildren()))
            {");
                    if (array)
                        body.Append(@"
                var __l = new ").Append(list).Append(@"();
                if (").Append(member).Append(@" is { } __e) __l.AddRange(__e);");
                    else if (settable)
                        body.Append(@"
                var __l = ").Append(member).Append(" ?? new ").Append(list).Append("();");
                    else
                        body.Append(@"
                if (").Append(member).Append(@" is { } __l)
                {");
                    body.Append(@"
                foreach (var __i in __s.GetChildren())
                {
                    // Como ConfigurationBinder: un elemento que no se puede enlazar se salta.
                    try
                    {");
                    if (Shape(element!, out _) is Kind.Object)
                        body.Append(@"
                        if (global::System.Linq.Enumerable.Any(__i.GetChildren()))
                        {
                            var __o = new ").Append(New(element!)).Append(@"();
                            ").Append(Write(element!)).Append(@"(__i, __o);
                            __l.Add(__o);
                        }
                        else
                        {
                            // Sin hijos (objeto vacio o un valor suelto): ConfigurationBinder anade una instancia por defecto.
                            __l.Add(new ").Append(New(element!)).Append(@"());
                        }");
                    else
                        body.Append(@"
                        if (__i.Value is { } __iv) __l.Add(").Append(Parse(element!, "__iv")).Append(");");
                    body.Append(@"
                    }
                    catch
                    {
                    }
                }");
                    if (array)
                        body.Append(@"
                ").Append(member).Append(" = __l.ToArray();");
                    else if (settable)
                        body.Append(@"
                ").Append(member).Append(" = __l;");
                    else
                        body.Append(@"
                }");
                    body.Append(@"
            }
        }");
                    break;
            }

            n++;
        }

        _code.Append(@"
    // ").Append(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString()).Append(@": enlace generado (sin reflexion), mismas reglas que ConfigurationBinder.Bind.
    private static void ").Append(name).Append("(").Append(IConfiguration).Append(" __c, ").Append(New(type)).Append(@" __t)
    {").Append(body).Append(@"
    }
");
        return name;
    }

    const string ConvertHelper = @"
    private static T " + Prefix + @"Convert<T>(string __value, " + IConfiguration + @" __config, string __key, global::System.Func<string, T> __parse)
    {
        try
        {
            return __parse(__value);
        }
        catch (global::System.Exception __e)
        {
            var __path = __config is global::Microsoft.Extensions.Configuration.IConfigurationSection __s
                ? global::Microsoft.Extensions.Configuration.ConfigurationPath.Combine(__s.Path, __key)
                : __key;

            throw new global::System.InvalidOperationException($""Failed to convert configuration value at '{__path}' to type '{typeof(T)}'."", __e);
        }
    }
";

    /// <summary>Expresion que convierte el string <paramref name="v"/> en <paramref name="type"/> como su <c>TypeConverter</c> invariante, o null si no es escalar.</summary>
    static string? Parse(ITypeSymbol type, string v)
    {
        const string Invariant = "global::System.Globalization.CultureInfo.InvariantCulture";
        const string Styles = "global::System.Globalization.NumberStyles.";

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            return Parse(nullable.TypeArguments[0], v) is { } inner ? "(" + v + ".Length == 0 ? null : (" + Declared(type) + ")" + inner + ")" : null;

        if (type.TypeKind is TypeKind.Enum) return "global::System.Enum.Parse<" + New(type) + ">(" + v + ", true)";

        switch (type.SpecialType)
        {
            case SpecialType.System_String: return v;
            case SpecialType.System_Boolean: return "bool.Parse(" + v + ")";
            case SpecialType.System_Char:
                return "(" + v + ".Trim() is { Length: 1 } __ch ? __ch[0] : " + v + ".Length == 0 ? '\\0' : throw new global::System.FormatException())";
            case SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64:
                // Como BaseNumberConverter: "#", "0x" y "&h" son hexadecimal.
                var hex = "global::System.Convert.To" + type.MetadataName + "(__h.Substring(";
                return "(" + v + ".Trim() is var __h && __h.Length > 0 && __h[0] == '#' ? " + hex + "1), 16) : __h.StartsWith(\"0x\", global::System.StringComparison.OrdinalIgnoreCase) || __h.StartsWith(\"&h\", global::System.StringComparison.OrdinalIgnoreCase) ? "
                    + hex + "2), 16) : " + New(type) + ".Parse(__h, " + Styles + "Integer, " + Invariant + "))";
            case SpecialType.System_Single or SpecialType.System_Double:
                return New(type) + ".Parse(" + v + ", " + Styles + "Float, " + Invariant + ")";
            case SpecialType.System_Decimal:
                return "decimal.Parse(" + v + ", " + Styles + "Float, " + Invariant + ")";
            case SpecialType.System_DateTime:
                return "(" + v + ".Trim().Length == 0 ? default : global::System.DateTime.Parse(" + v + ", " + Invariant + "))";
        }

        return type.ToDisplayString() switch
        {
            "System.Guid" => "global::System.Guid.Parse(" + v + ")",
            "System.TimeSpan" => "global::System.TimeSpan.Parse(" + v + ", " + Invariant + ")",
            "System.DateTimeOffset" => "(" + v + ".Trim().Length == 0 ? default : global::System.DateTimeOffset.Parse(" + v + ", " + Invariant + "))",
            "System.DateOnly" => "global::System.DateOnly.Parse(" + v + ", " + Invariant + ")",
            "System.TimeOnly" => "global::System.TimeOnly.Parse(" + v + ", " + Invariant + ")",
            // Como UriTypeConverter: "" es null.
            "System.Uri" or "System.Uri?" => "(" + v + ".Length == 0 ? null : new global::System.Uri(" + v + ", global::System.UriKind.RelativeOrAbsolute))",
            _ => null
        };
    }

    static string Declared(ITypeSymbol type) => type.ToDisplayString(DeclaredFormat);

    static string New(ITypeSymbol type) => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    static string Literal(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
