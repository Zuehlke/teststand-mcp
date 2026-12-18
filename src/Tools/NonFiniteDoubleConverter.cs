using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TestStandMCP.Tools;

/// <summary>
/// Writes a non-finite double as the TestStand expression constant that produces it (<c>"NAN"</c>,
/// <c>"IND"</c>, <c>"INF"</c>, <c>"-INF"</c>) instead of letting System.Text.Json throw, which used to
/// drop a whole tool response for one NaN default value (issue #58). Finite values stay JSON numbers.
/// </summary>
/// <remarks>
/// Measured on TestStand 2026 by evaluating the constants: <c>NAN</c> = <c>0xFFFF000000000001</c>,
/// <c>IND</c> = <c>0xFFF8000000000000</c>. Both carry the sign bit, so only the exact IND pattern tells
/// them apart. .NET's own <see cref="double.NaN"/> has that same pattern and therefore also reads as IND.
/// </remarks>
public sealed class NonFiniteDoubleConverter : JsonConverter<double>
{
    private const long IndBits = unchecked((long)0xFFF8000000000000);
    private const long NanBits = unchecked((long)0xFFFF000000000001);

    /// <summary>The text written for a non-finite value, or null for a finite one.</summary>
    public static string? NameOf(double value) =>
        double.IsPositiveInfinity(value) ? "INF"
        : double.IsNegativeInfinity(value) ? "-INF"
        : !double.IsNaN(value) ? null
        : BitConverter.DoubleToInt64Bits(value) == IndBits ? "IND" : "NAN";

    /// <summary>A number as text: the constant for a non-finite value, else invariant culture.</summary>
    public static string Format(double value) =>
        NameOf(value) ?? value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses a number the way the write tools accept it: the TestStand constants <c>NAN</c>, <c>IND</c>,
    /// <c>INF</c>, <c>+INF</c>, <c>-INF</c> (case-insensitive, as TestStand's own expressions take them, so
    /// <c>NaN</c> is TestStand's NAN and not .NET's IND-patterned <see cref="double.NaN"/>), otherwise an
    /// invariant-culture number (which also takes .NET's <c>Infinity</c>).
    /// </summary>
    public static bool TryParse(string? text, out double value)
    {
        switch (text?.Trim().ToUpperInvariant())
        {
            case "NAN":                 value = BitConverter.Int64BitsToDouble(NanBits); return true;
            case "IND":                 value = BitConverter.Int64BitsToDouble(IndBits); return true;
            case "INF" or "+INF":       value = double.PositiveInfinity; return true;
            case "-INF":                value = double.NegativeInfinity; return true;
        }
        return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
    }

    /// <summary><see cref="TryParse"/> that throws <see cref="FormatException"/> on bad input.</summary>
    public static double Parse(string? text) =>
        TryParse(text, out double value) ? value : throw new FormatException($"'{text}' is not a number.");

    /// <inheritdoc/>
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDouble();

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
    {
        if (NameOf(value) is { } name) writer.WriteStringValue(name);
        else writer.WriteNumberValue(value);
    }
}
