using System.Globalization;

namespace SgpSimulator.Configurator;

public enum AbnormalityMode
{
    /// <summary>The normal value changed by Amount percent (+20 = 20% higher, -30 = 30% lower).</summary>
    Percent,

    /// <summary>The value replaced by Amount.</summary>
    Value
}

/// <summary>A parameter of a live equipment forced out of its normal pattern from StartedAt until stopped.</summary>
/// <param name="Tag">Index of the tag (output column) in the equipment.</param>
public sealed record Abnormality(int Tag, string TagName, AbnormalityMode Mode, double Amount, DateTimeOffset StartedAt)
{
    public string Description => Mode == AbnormalityMode.Percent
        ? $"{Amount.ToString("+0.##;-0.##", CultureInfo.InvariantCulture)} %"
        : $"= {Amount.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The abnormal value for a normal one; text that is not a number is left as it is.</summary>
    public object? Apply(object? value)
    {
        double? normal = value switch
        {
            double number => number,
            string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
            IConvertible number when value is not string and not bool => number.ToDouble(CultureInfo.InvariantCulture),
            _ => null
        };
        if (Mode == AbnormalityMode.Percent && normal is null) return value;
        var abnormal = Mode == AbnormalityMode.Value ? Amount : normal!.Value * (1 + Amount / 100);
        // Values read from reference files are text: keep their number of decimals, so only the value differs.
        if (value is not string original) return abnormal;
        var point = original.IndexOf('.');
        var decimals = point < 0 ? 0 : original.Length - point - 1;
        return abnormal.ToString(decimals == 0 ? "0.##" : "F" + decimals, CultureInfo.InvariantCulture);
    }
}

/// <summary>A tag an abnormality can be applied to.</summary>
public sealed record TagInfo(int Index, string Name);
