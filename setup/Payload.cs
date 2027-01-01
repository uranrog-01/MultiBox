using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiBox.Setup;

public sealed class PayloadManifest
{
    public string? Version { get; set; }
    public string? Generated { get; set; }
    public long TotalBytes { get; set; }
    public List<PayloadFileEntry> Files { get; set; } = new();
}

public sealed class PayloadFileEntry
{
    public string? Path { get; set; }
    public long Bytes { get; set; }
}

/// <summary>
/// Reads integral JSON numbers even when written in floating-point form (e.g.
/// "120971510.0" from PowerShell 7's ConvertTo-Json). Older shipped setup
/// manifests use that form, and System.Text.Json rejects it for Int64 by default.
/// </summary>
internal sealed class LenientInt64Converter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt64(out long exact)) return exact;
            if (reader.TryGetDecimal(out decimal decimalValue) &&
                decimalValue == decimal.Truncate(decimalValue) &&
                decimalValue >= long.MinValue && decimalValue <= long.MaxValue)
                return (long)decimalValue;
        }
        else if (reader.TokenType == JsonTokenType.String &&
                 long.TryParse(reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return parsed;
        }
        throw new JsonException("Expected an integer JSON value.");
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}

/// <summary>Access to the embedded MultiBox application payload (produced by build-setup.ps1).</summary>
public static class Payload
{
    public const string ZipResourceName = "MultiBox.Payload.Zip";
    public const string ManifestResourceName = "MultiBox.Payload.Manifest";

    private static readonly Lazy<bool> _embedded = new(() =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo(ZipResourceName) is not null);

    public static bool IsEmbedded => _embedded.Value;

    public static PayloadManifest LoadManifest()
    {
        var asm = Assembly.GetExecutingAssembly();
        using Stream? stream = asm.GetManifestResourceStream(ManifestResourceName)
            ?? throw new InvalidOperationException("Payload manifest is not embedded in this build.");
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new LenientInt64Converter());
        var manifest = JsonSerializer.Deserialize<PayloadManifest>(stream, options)
            ?? throw new InvalidOperationException("Payload manifest is empty or invalid.");
        return manifest;
    }

    public static Stream OpenZip()
    {
        var asm = Assembly.GetExecutingAssembly();
        return asm.GetManifestResourceStream(ZipResourceName)
            ?? throw new InvalidOperationException("Payload archive is not embedded in this build.");
    }

    public static string HumanSize(long bytes) => bytes switch
    {
        >= 1_073_741_824 => $"{bytes / 1_073_741_824.0:0.#} GB",
        >= 1_048_576 => $"{bytes / 1_048_576.0:0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} B"
    };
}
