using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.Core.Networking;

/// <summary>An address with the length of its network, as an adapter has it: 192.168.100.1/24. A string in JSON.</summary>
[JsonConverter(typeof(TextConverter))]
public readonly record struct Ipv4HostAddress
{
    public Ipv4HostAddress(Ipv4Address address, int length)
    {
        Address = address;
        Network = Ipv4Prefix.Containing(address, length);
    }

    public Ipv4Address Address { get; }

    /// <summary>192.168.100.0/24 for 192.168.100.1/24.</summary>
    public Ipv4Prefix Network { get; }

    /// <exception cref="FormatException">The text is not an address with a length. The message is ready to show.</exception>
    public static Ipv4HostAddress Parse(string? text) =>
        TryParse(text, out var address)
            ? address
            : throw new FormatException($"'{text}' is not an address with the length of its network. It looks like 192.168.100.1/24.");

    public static bool TryParse([NotNullWhen(true)] string? text, out Ipv4HostAddress address)
    {
        var valid = Ipv4Prefix.TryParseHost(text, out var host, out var network);
        address = valid ? new Ipv4HostAddress(host, network.Length) : default;
        return valid;
    }

    public override string ToString() => $"{Address}/{Network.Length}";

    private sealed class TextConverter : JsonConverter<Ipv4HostAddress>
    {
        public override Ipv4HostAddress Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && TryParse(reader.GetString(), out var address)
                ? address
                : throw new JsonException("Expected an address with the length of its network, such as \"192.168.100.1/24\".");

        public override void Write(Utf8JsonWriter writer, Ipv4HostAddress value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
