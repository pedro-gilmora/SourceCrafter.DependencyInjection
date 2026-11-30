using System.Linq;

using FluentAssertions;

using Xunit;

namespace SourceCrafter.DependencyInjection.Tests;

/// <summary>
/// La extension de configuracion emite un <c>partial</c> aparte del contenedor. Roslyn
/// ejecuta los dos generadores sobre la <b>misma</b> compilacion de entrada, asi que
/// ninguno ve la salida del otro: el unico contrato entre ellos es el <b>nombre</b> del
/// miembro.
///
/// <para>Ese contrato se estaba incumpliendo en silencio. El contenedor principal emitia la
/// referencia a <c>Settings</c>, pero la extension no emitia absolutamente nada, y el
/// resultado era un contenedor que no compilaba (<c>CS0103</c>) sin ninguna pista de la
/// causa. Eran los dos errores que el repositorio arrastraba en <c>Test.Data</c>, dados por
/// buenos como "datos de prueba rotos".</para>
/// </summary>
public class ConfigurationCompositionTests
{
	/// <summary>
	/// <c>JsonConfigurationAttribute</c> admite <c>AttributeTargets.Assembly</c>, que es
	/// donde vive naturalmente: el fichero de configuracion es del ensamblado, no de un
	/// contenedor concreto. La extension solo miraba los atributos de la clase.
	/// </summary>
	const string AssemblyLevelConfiguration = """
		using SourceCrafter.DependencyInjection.Attributes;
		using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;

		[assembly: JsonConfiguration]

		namespace Probe;

		public class AppSettings { public string? Setting1 { get; set; } }

		public class Database(AppSettings settings) { }

		[ServiceProvider]
		[JsonSetting<AppSettings>("AppSettings")]
		[Singleton<Database>]
		public partial class Container { }
		""";

	[Fact]
	public void AnAssemblyLevelJsonConfigurationIsHonored()
	{
		var result = GeneratorHarness.RunWithConfiguration(AssemblyLevelConfiguration);

		result.Sources.Keys.Should().Contain(k => k.Contains("msConfig"),
			"la extension tiene que emitir su parcial");
	}

	/// <summary>
	/// La comprobacion que de verdad importa: el contenedor completo compila. Cubre el
	/// contrato entre ambos generadores, no solo que cada uno emita algo.
	/// </summary>
	[Fact]
	public void TheContainerAndItsConfigurationPartialCompileTogether()
	{
		var result = GeneratorHarness.RunWithConfiguration(AssemblyLevelConfiguration);

		result.Errors.Should().BeEmpty();
	}

	/// <summary>
	/// El miembro que el contenedor referencia y el que la extension emite tienen que
	/// llamarse igual. Es todo lo que los une.
	/// </summary>
	[Fact]
	public void TheSettingMemberTheContainerReferencesIsTheOneTheExtensionEmits()
	{
		var result = GeneratorHarness.RunWithConfiguration(AssemblyLevelConfiguration);

		var container = result.Source("Container");
		var partial = result.Sources.First(s => s.Key.Contains("msConfig")).Value;

		container.Should().Contain("Settings", "el contenedor referencia el miembro");
		partial.Should().Contain("AppSettings Settings", "la extension lo emite");
	}

	/// <summary>
	/// Un <c>JsonSetting</c> solo se registra si su <c>JsonConfiguration</c> ya se
	/// proceso. Con una sola pasada eso dependia del orden en que el autor escribiera los
	/// atributos; aqui la configuracion va <b>despues</b> del setting a proposito.
	/// </summary>
	[Fact]
	public void TheOrderOfTheAttributesDoesNotMatter()
	{
		var result = GeneratorHarness.RunWithConfiguration("""
			using SourceCrafter.DependencyInjection.Attributes;
			using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;

			namespace Probe;

			public class AppSettings { public string? Setting1 { get; set; } }

			public class Database(AppSettings settings) { }

			[ServiceProvider]
			[JsonSetting<AppSettings>("AppSettings")]
			[JsonConfiguration]
			[Singleton<Database>]
			public partial class Container { }
			""");

		result.Errors.Should().BeEmpty();
	}

	/// <summary>
	/// El fichero se busca junto a la aplicacion (donde la compilacion copia <c>appsettings.json</c>), no en el directorio actual:
	/// una aplicacion publicada lanzada desde otra carpeta, o un servicio (directorio actual System32), leia configuracion vacia
	/// sin ningun error, porque el fichero es opcional por defecto.
	/// </summary>
	[Fact]
	public void TheSettingsFileIsResolvedNextToTheApplication()
	{
		var partial = GeneratorHarness.RunWithConfiguration(AssemblyLevelConfiguration).Sources.First(s => s.Key.Contains("msConfig")).Value;

		partial.Should().Contain("global::System.IO.Path.Combine(global::System.AppContext.BaseDirectory, \"appsettings\")")
			.And.NotContain("GetFullPath");
	}

	/// <summary>
	/// Objetos, escalares, arrays y listas se enlazan con codigo generado: sin <c>ConfigurationBinder.Bind</c>/<c>GetValue</c> (reflexion,
	/// que el recorte de Native AOT puede vaciar) y sin SCDI28.
	/// </summary>
	[Fact]
	public void SupportedSettingsAreBoundWithoutReflection()
	{
		var result = GeneratorHarness.RunWithConfiguration("""
			using SourceCrafter.DependencyInjection.Attributes;
			using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;

			namespace Probe;

			public class Host { public string Address { get; set; } = ""; public int? Port { get; set; } }
			public class Options { public long Epoch { get; set; } public Host[] Hosts { get; set; } = []; public System.Collections.Generic.List<string> Tags { get; } = []; public Host? Main { get; set; } }

			[ServiceProvider]
			[JsonConfiguration]
			[JsonSetting<Options>("Options")]
			public partial class Container { }

			[ServiceProvider]
			[JsonConfiguration]
			[JsonSetting<int>("Timeout")]
			public partial class Scalar { }
			""");

		result.Errors.Should().BeEmpty();
		result.HasDiagnostic("SCDI28").Should().BeFalse();

		var partials = string.Concat(result.Sources.Where(s => s.Key.Contains("msConfig")).Select(s => s.Value));
		partials.Should().NotContain(".Bind(").And.NotContain("GetValue<")
			.And.Contain(".GetSection(\"Options\"), setting);").And.Contain("private static void __scdi_Bind0(");
	}

	/// <summary>Una forma no soportada (aqui un diccionario y un setter <c>init</c>) sigue con <c>ConfigurationBinder</c> y lo avisa con SCDI28.</summary>
	[Fact]
	public void UnsupportedSettingsFallBackToReflectionWithSCDI28()
	{
		var result = GeneratorHarness.RunWithConfiguration("""
			using SourceCrafter.DependencyInjection.Attributes;
			using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;

			namespace Probe;

			public class Mapped { public System.Collections.Generic.Dictionary<string, int> Map { get; set; } = new(); }
			public class Init { public string? Name { get; init; } }

			[ServiceProvider]
			[JsonConfiguration]
			[JsonSetting<Mapped>("Mapped")]
			public partial class Container { }

			[ServiceProvider]
			[JsonConfiguration]
			[JsonSetting<Init>("Init")]
			public partial class Other { }
			""");

		result.Errors.Should().BeEmpty();

		var warnings = result.GeneratorDiagnostics.Where(d => d.Id == "SCDI28").Select(d => d.GetMessage()).ToList();
		warnings.Should().HaveCount(2);
		warnings.Should().Contain(m => m.Contains("'Mapped'") && m.Contains("'Map' has an unsupported type"));
		warnings.Should().Contain(m => m.Contains("'Init'") && m.Contains("'Name' is init-only"));
		string.Concat(result.Sources.Where(s => s.Key.Contains("msConfig")).Select(s => s.Value)).Should().Contain(".Bind(setting);");
	}
}
