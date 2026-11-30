using FluentAssertions;

using Microsoft.Extensions.Configuration;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;

using Xunit;

namespace SourceCrafter.DependencyInjection.Tests.Binding;

/// <summary>
/// <c>[JsonSetting]</c> enlazado por codigo generado (sin <c>ConfigurationBinder.Bind</c>, seguro con recorte y Native AOT): mismo
/// resultado que el enlace por reflexion sobre el mismo fichero, incluidos los casos limite (elementos que no convierten, objetos vacios,
/// arrays con valores previos, listas de solo lectura, <c>[ConfigurationKeyName]</c>, propiedades heredadas y de solo lectura).
/// </summary>
public class ConfigurationBindingTests
{
    static IConfiguration Load(string file) => new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, file), false, false).Build();

    [Fact]
    public void GeneratedBindingMatchesConfigurationBinder()
    {
        var expected = new ProbeSettings();
        Load("binding-settings.json").GetSection("Probe").Bind(expected);

        var bound = new BindingContainer().Settings;

        bound.Should().BeEquivalentTo(expected, o => o.RespectingRuntimeTypes());
        // Comprobaciones explicitas de los casos limite (por si los dos caminos coincidieran en un error).
        bound.Count.Should().Be(42);
        bound.Maybe.Should().Be(1, "a null result (empty Nullable) does not overwrite");
        bound.Flags.Should().Be(ProbeFlags.A | ProbeFlags.C);
        bound.Numbers.Should().Equal(1, 3);
        bound.Kept.Should().Equal("initial", "added");
        bound.Tags.Should().Equal("a", "b");
        bound.Fixed.Value.Should().Be(8);
        bound.Renamed.Should().Be("by key name");
        bound.ReadOnlyCount.Should().Be(5);
        // Enteros en hexadecimal como BaseNumberConverter (#, 0x, &h).
        bound.Mask.Should().Be(255);
        bound.Hash.Should().Be(31);
        bound.Short.Should().Be(16);
        bound.HexNumbers.Should().Equal(16, 32, 5);
        bound.NoLink.Should().Be(new Uri("kept", UriKind.Relative), "an empty Uri converts to null, which does not overwrite");
        // {} y un valor suelto dan una instancia por defecto; el que no convierte se salta.
        bound.Entries.Select(e => e.Address).Should().Equal("10.0.0.1:5000", "", "node-b:5000", "");
    }

    [Fact]
    public void AValueThatDoesNotConvertThrowsLikeConfigurationBinder()
    {
        var reflection = () => Load("binding-bad.json").GetSection("Probe").Bind(new ProbeSettings());
        var generated = () => new BadBindingContainer().Settings;

        reflection.Should().Throw<InvalidOperationException>().WithMessage("*Probe:Count*");
        generated.Should().Throw<InvalidOperationException>().WithMessage("*Probe:Count*").WithInnerException<FormatException>();
    }

    [Fact]
    public void ScalarSettingIsReadWithoutGetValue()
    {
        new ScalarContainer().Settings.Should().Be(42);
    }
}

[ServiceProvider]
[JsonConfiguration("binding-settings", handleEnviroments: false)]
[JsonSetting<ProbeSettings>("Probe")]
public partial class BindingContainer;

[ServiceProvider]
[JsonConfiguration("binding-bad", handleEnviroments: false)]
[JsonSetting<ProbeSettings>("Probe")]
public partial class BadBindingContainer;

[ServiceProvider]
[JsonConfiguration("binding-settings", handleEnviroments: false)]
[JsonSetting<int>("Probe:Count")]
public partial class ScalarContainer;

public enum ProbeMode { First, Second }

[Flags]
public enum ProbeFlags { None = 0, A = 1, B = 2, C = 4 }

public class ProbeBase
{
    public string? FromBase { get; set; }
}

public sealed class ProbeSettings : ProbeBase
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public long Big { get; set; }
    public bool Enabled { get; set; }
    public double Ratio { get; set; }
    public decimal Money { get; set; }
    public ProbeMode Mode { get; set; }
    public ProbeFlags Flags { get; set; }
    public Guid Id { get; set; }
    public TimeSpan Timeout { get; set; }
    public DateTime When { get; set; }
    public int? Maybe { get; set; } = 1;
    public int? MaybeSet { get; set; }
    public Uri? Link { get; set; }
    public Uri? NoLink { get; set; } = new("kept", UriKind.Relative);
    public List<Uri?> Links { get; set; } = [];
    public int Mask { get; set; }
    public long Hash { get; set; }
    public ushort Short { get; set; }
    public int[] HexNumbers { get; set; } = [];
    public char Letter { get; set; }

    [ConfigurationKeyName("renamed")]
    public string? Renamed { get; set; }

    public int ReadOnlyCount => 5;
    public ProbeInner? Nested { get; set; }
    public ProbeInner Fixed { get; } = new() { Value = 1 };
    public ProbeEntry[] Entries { get; set; } = [];
    public int[] Numbers { get; set; } = [];
    public List<string> Tags { get; } = [];
    public string[] Kept { get; set; } = ["initial"];
    public List<string>? Empty { get; set; }
    public string? Missing { get; set; } = "default";
    public string Untouched { get; set; } = "untouched";
}

public sealed class ProbeInner
{
    public int Value { get; set; }
    public ProbeDeeper? Deeper { get; set; }
}

public sealed class ProbeDeeper
{
    public string? Text { get; set; }
}

public sealed class ProbeEntry
{
    public string Address { get; set; } = "";
    public string? Zone { get; set; }
    public int Port { get; set; }
}
