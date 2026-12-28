using System.Globalization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime.Delegation;

/// <summary>Immutable USD ceilings for one confirmed region session.</summary>
internal readonly record struct RegionBudget(decimal Unit, decimal Maximum)
{
    internal static RegionBudget FromQuote(RegionQuoteDto quote, int calls)
    {
        var unit = Usd(quote.UnitPriceUsd);
        var maximum = Usd(quote.MaximumUsd);
        if (unit * calls != maximum || quote.Target == RunTarget.Personal && maximum != 0)
            throw new InvalidDataException("Inconsistent region quote.");
        return new(unit, maximum);
    }

    // Amounts use the server's decimal(28,12) representation. Reject extra digits
    // before decimal parsing can silently round them into an authorized amount.
    internal static decimal Usd(string? value)
    {
        if (value is not { Length: > 0 and <= 29 } || !char.IsAsciiDigit(value[0]) || !char.IsAsciiDigit(value[^1]))
            throw new InvalidDataException("Missing or invalid USD amount.");
        int dot = value.IndexOf('.');
        if ((dot < 0 ? value.Length : dot) > 16 || dot >= 0 && value.Length - dot - 1 > 12 ||
            !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            throw new InvalidDataException("Invalid USD precision.");
        return amount;
    }
}
