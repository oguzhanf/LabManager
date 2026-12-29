using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.Core.Networking;

/// <summary>
/// An IPv4 network such as 192.168.100.0/24. It always starts at its network address, so equal networks are equal
/// values. In JSON it is a string.
/// </summary>
[JsonConverter(typeof(TextConverter))]
public readonly record struct Ipv4Prefix : IComparable<Ipv4Prefix>
{
    private Ipv4Prefix(uint network, int length)
    {
        Network = new Ipv4Address(network);
        Length = length;
    }

    /// <summary>The first address. On a prefix shorter than /31 it names the network, and no machine can have it.</summary>
    public Ipv4Address Network { get; }

    /// <summary>The number of leading bits that all addresses share: 24 for a /24.</summary>
    public int Length { get; }

    /// <summary>The last address. On a prefix shorter than /31 it is the broadcast address.</summary>
    public Ipv4Address Last => new(Network.Value | ~MaskBits(Length));

    /// <summary>255.255.255.0 for a /24.</summary>
    public Ipv4Address Mask => new(MaskBits(Length));

    /// <summary>All addresses, with the network and broadcast address.</summary>
    public long AddressCount => 1L << (32 - Length);

    /// <summary>The first address a machine can have. A /31 or /32 has no network address to leave out.</summary>
    public Ipv4Address FirstUsable => Length >= 31 ? Network : new Ipv4Address(Network.Value + 1);

    /// <summary>The last address a machine can have.</summary>
    public Ipv4Address LastUsable => Length >= 31 ? Last : new Ipv4Address(Last.Value - 1);

    /// <summary>The network of this length that an address is in.</summary>
    public static Ipv4Prefix Containing(Ipv4Address address, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 32);

        return new Ipv4Prefix(address.Value & MaskBits(length), length);
    }

    /// <summary>The smallest network that holds all of these.</summary>
    public static Ipv4Prefix Covering(IEnumerable<Ipv4Prefix> prefixes)
    {
        Ipv4Prefix? covering = null;

        foreach (var prefix in prefixes)
        {
            var wider = covering ?? prefix;
            while (!wider.Contains(prefix)) wider = Containing(wider.Network, wider.Length - 1);
            covering = wider;
        }

        return covering ?? throw new ArgumentException("There is no prefix to cover.", nameof(prefixes));
    }

    /// <exception cref="FormatException">The text is not a prefix. The message is ready to show.</exception>
    public static Ipv4Prefix Parse(string? text) =>
        TryParse(text, out var prefix, out var problem) ? prefix : throw new FormatException(problem);

    public static bool TryParse([NotNullWhen(true)] string? text, out Ipv4Prefix prefix) => TryParse(text, out prefix, out _);

    /// <summary>
    /// Reads a network in the form 192.168.100.0/24. An address inside the network, such as 192.168.100.5/24, is
    /// refused rather than silently corrected: it is often a typing mistake. Use <see cref="TryParseHost"/> where
    /// such text is expected.
    /// </summary>
    /// <param name="problem">Why it was refused, ready to show.</param>
    public static bool TryParse(
        [NotNullWhen(true)] string? text, out Ipv4Prefix prefix, [NotNullWhen(false)] out string? problem)
    {
        if (!TryParseHost(text, out var address, out prefix))
        {
            problem = $"'{text}' is not a network. A network looks like 192.168.100.0/24.";
            return false;
        }

        if (address != prefix.Network)
        {
            problem = $"'{text}' is an address in a network, not the network. The network is {prefix}.";
            prefix = default;
            return false;
        }

        problem = null;
        return true;
    }

    /// <summary>Reads an address with the length of its network: 192.168.100.5/24 is .5 in 192.168.100.0/24.</summary>
    public static bool TryParseHost([NotNullWhen(true)] string? text, out Ipv4Address address, out Ipv4Prefix network)
    {
        address = default;
        network = default;

        var parts = text?.Trim().Split('/');
        if (parts is not { Length: 2 }) return false;

        if (parts[1].Length is 0 or > 2 || !parts[1].All(char.IsAsciiDigit)) return false;

        var length = int.Parse(parts[1], CultureInfo.InvariantCulture);
        if (length > 32 || !Ipv4Address.TryParse(parts[0], out address)) return false;

        network = Containing(address, length);
        return true;
    }

    public bool Contains(Ipv4Address address) => (address.Value & MaskBits(Length)) == Network.Value;

    /// <summary>True when every address of the other network is in this one.</summary>
    public bool Contains(Ipv4Prefix other) => other.Length >= Length && Contains(other.Network);

    /// <summary>True when the two share an address. One of them then contains the other.</summary>
    public bool Overlaps(Ipv4Prefix other) => Contains(other) || other.Contains(this);

    /// <summary>The address at a position: 0 is the network address and 1 is normally the gateway.</summary>
    public Ipv4Address AddressAt(long index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, AddressCount);

        return new Ipv4Address((uint)(Network.Value + index));
    }

    /// <summary>
    /// All subnets of this length, in order. They are made one at a time, so taking the first few of a large
    /// network costs nothing.
    /// </summary>
    public IEnumerable<Ipv4Prefix> Split(int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 32);

        return Enumerate(this, length);

        static IEnumerable<Ipv4Prefix> Enumerate(Ipv4Prefix whole, int length)
        {
            var size = 1L << (32 - length);
            for (long at = whole.Network.Value; at <= whole.Last.Value; at += size)
                yield return new Ipv4Prefix((uint)at, length);
        }
    }

    /// <summary>By address, and the wider network first.</summary>
    public int CompareTo(Ipv4Prefix other)
    {
        var byNetwork = Network.CompareTo(other.Network);
        return byNetwork != 0 ? byNetwork : Length.CompareTo(other.Length);
    }

    public override string ToString() => $"{Network}/{Length}";

    private static uint MaskBits(int length) => length == 0 ? 0 : uint.MaxValue << (32 - length);

    private sealed class TextConverter : JsonConverter<Ipv4Prefix>
    {
        public override Ipv4Prefix Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("Expected a network such as \"192.168.100.0/24\".");

            return TryParse(reader.GetString(), out var prefix, out var problem) ? prefix : throw new JsonException(problem);
        }

        public override void Write(Utf8JsonWriter writer, Ipv4Prefix value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
