using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.Core.Networking;

/// <summary>An IPv4 address. In JSON it is a string: "192.168.100.10".</summary>
[JsonConverter(typeof(TextConverter))]
public readonly record struct Ipv4Address(uint Value) : IComparable<Ipv4Address>
{
    /// <exception cref="FormatException">The text is not an IPv4 address. The message is ready to show.</exception>
    public static Ipv4Address Parse(string? text) =>
        TryParse(text, out var address)
            ? address
            : throw new FormatException($"'{text}' is not an IPv4 address. An address looks like 192.168.100.10.");

    /// <summary>
    /// Reads four decimal numbers. A number with a leading zero is refused, because some tools read it as octal:
    /// 010.0.0.1 would be 8.0.0.1 there.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out Ipv4Address address)
    {
        address = default;

        var parts = text?.Trim().Split('.');
        if (parts is not { Length: 4 }) return false;

        uint value = 0;
        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3 || !part.All(char.IsAsciiDigit) || (part.Length > 1 && part[0] == '0')) return false;

            var number = uint.Parse(part, CultureInfo.InvariantCulture);
            if (number > 255) return false;

            value = (value << 8) | number;
        }

        address = new Ipv4Address(value);
        return true;
    }

    public int CompareTo(Ipv4Address other) => Value.CompareTo(other.Value);

    public override string ToString() =>
        $"{Value >> 24}.{(Value >> 16) & 255}.{(Value >> 8) & 255}.{Value & 255}";

    private sealed class TextConverter : JsonConverter<Ipv4Address>
    {
        public override Ipv4Address Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && TryParse(reader.GetString(), out var address)
                ? address
                : throw new JsonException("Expected an IPv4 address such as \"192.168.100.10\".");

        public override void Write(Utf8JsonWriter writer, Ipv4Address value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
