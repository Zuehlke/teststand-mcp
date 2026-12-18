using System;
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

    /// <summary>The text written for a non-finite value, or null for a finite one.</summary>
    public static string? NameOf(double value) =>
        double.IsPositiveInfinity(value) ? "INF"
        : double.IsNegativeInfinity(value) ? "-INF"
        : !double.IsNaN(value) ? null
        : BitConverter.DoubleToInt64Bits(value) == IndBits ? "IND" : "NAN";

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
