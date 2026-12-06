using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed record CalculatedSplit(
    long AttendeeId,
    long ShareOriginalMinor,
    long? ShareBaseUsdCents,
    decimal? SplitInputValue);

public sealed class SplitCalculatorService
{
    public IReadOnlyList<CalculatedSplit> CalculateDualCurrencySplits(
        string splitMode,
        long signedOriginalAmountMinor,
        long? signedBaseUsdCents,
        IReadOnlyList<SplitInputDto> inputs)
    {
        string normalizedMode = NormalizeSplitMode(splitMode);
        List<SplitInputDto> ordered = ValidateAndOrderInputs(inputs);

        long[] originalShares = AllocateSignedUnitsInternal(normalizedMode, signedOriginalAmountMinor, ordered);
        long?[] baseUsdShares = new long?[ordered.Count];

        if (signedBaseUsdCents.HasValue)
        {
            long[] computedUsdShares = normalizedMode == "Exact"
                ? AllocateProportionally(signedBaseUsdCents.Value, originalShares, ordered)
                : AllocateSignedUnitsInternal(normalizedMode, signedBaseUsdCents.Value, ordered);

            for (int i = 0; i < ordered.Count; i++)
            {
                baseUsdShares[i] = computedUsdShares[i];
            }
        }

        var results = new List<CalculatedSplit>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            decimal? inputValue = normalizedMode == "Equal" ? null : ordered[i].Value;
            results.Add(new CalculatedSplit(
                ordered[i].AttendeeId,
                originalShares[i],
                baseUsdShares[i],
                inputValue));
        }

        return results;
    }

    public IReadOnlyList<(long AttendeeId, long Share)> AllocateSignedUnits(
        string splitMode,
        long signedTotalUnits,
        IReadOnlyList<SplitInputDto> inputs)
    {
        string normalizedMode = NormalizeSplitMode(splitMode);
        List<SplitInputDto> ordered = ValidateAndOrderInputs(inputs);
        long[] shares = AllocateSignedUnitsInternal(normalizedMode, signedTotalUnits, ordered);

        var result = new List<(long AttendeeId, long Share)>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            result.Add((ordered[i].AttendeeId, shares[i]));
        }

        return result;
    }

    public IReadOnlyList<CalculatedSplit> RecalculateBaseUsdSplits(
        string splitMode,
        long signedOriginalAmountMinor,
        long signedBaseUsdCents,
        IReadOnlyList<ExpenseSplitEntity> existingSplits)
    {
        if (existingSplits is null || existingSplits.Count == 0)
        {
            throw new ArgumentException("At least one existing split is required to recalculate USD shares.", nameof(existingSplits));
        }

        string normalizedMode = NormalizeSplitMode(splitMode);
        var orderedExisting = existingSplits.OrderBy(s => s.AttendeeId).ToList();

        long[] baseUsdShares;
        if (normalizedMode == "Exact")
        {
            long[] originalShares = orderedExisting.Select(s => s.ShareOriginalMinor).ToArray();
            baseUsdShares = AllocateProportionally(
                signedBaseUsdCents,
                originalShares,
                orderedExisting.Select(s => new SplitInputDto(s.AttendeeId, s.SplitInputValue)).ToList());
        }
        else
        {
            var inputs = orderedExisting
                .Select(s => new SplitInputDto(s.AttendeeId, s.SplitInputValue))
                .ToList();
            baseUsdShares = AllocateSignedUnitsInternal(normalizedMode, signedBaseUsdCents, inputs);
        }

        var results = new List<CalculatedSplit>(orderedExisting.Count);
        for (int i = 0; i < orderedExisting.Count; i++)
        {
            results.Add(new CalculatedSplit(
                orderedExisting[i].AttendeeId,
                orderedExisting[i].ShareOriginalMinor,
                baseUsdShares[i],
                orderedExisting[i].SplitInputValue));
        }

        return results;
    }

    public static string NormalizeSplitMode(string? splitMode)
    {
        if (string.IsNullOrWhiteSpace(splitMode))
        {
            throw new ArgumentException("SplitMode is required.", nameof(splitMode));
        }

        return splitMode.Trim().ToLowerInvariant() switch
        {
            "equal" => "Equal",
            "exact" => "Exact",
            "percent" => "Percent",
            "shares" => "Shares",
            _ => throw new ArgumentException($"Unsupported SplitMode '{splitMode}'. Must be Equal, Exact, Percent, or Shares.", nameof(splitMode))
        };
    }

    private static List<SplitInputDto> ValidateAndOrderInputs(IReadOnlyList<SplitInputDto> inputs)
    {
        if (inputs is null || inputs.Count == 0)
        {
            throw new ArgumentException("At least one split participant is required.", nameof(inputs));
        }

        var seen = new HashSet<long>();
        foreach (var item in inputs)
        {
            if (item.AttendeeId <= 0)
            {
                throw new ArgumentException($"AttendeeId must be positive, got {item.AttendeeId}.", nameof(inputs));
            }

            if (!seen.Add(item.AttendeeId))
            {
                throw new ArgumentException($"Duplicate AttendeeId {item.AttendeeId} in split participants.", nameof(inputs));
            }
        }

        return inputs.OrderBy(i => i.AttendeeId).ToList();
    }

    private static long[] AllocateSignedUnitsInternal(
        string normalizedMode,
        long signedTotalUnits,
        IReadOnlyList<SplitInputDto> ordered)
    {
        long absTotal = Math.Abs(signedTotalUnits);
        long sign = signedTotalUnits < 0 ? -1L : 1L;
        int count = ordered.Count;

        long[] absShares = normalizedMode switch
        {
            "Equal" => AllocateEqual(absTotal, count),
            "Exact" => AllocateExact(absTotal, ordered),
            "Percent" => AllocatePercent(absTotal, ordered),
            "Shares" => AllocateByWeights(absTotal, ordered),
            _ => throw new ArgumentException($"Unsupported SplitMode '{normalizedMode}'.", nameof(normalizedMode))
        };

        var result = new long[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = absShares[i] * sign;
        }

        return result;
    }

    private static long[] AllocateEqual(long absTotal, int count)
    {
        long baseShare = absTotal / count;
        int remainder = (int)(absTotal % count);

        var shares = new long[count];
        for (int i = 0; i < count; i++)
        {
            shares[i] = i < remainder ? baseShare + 1 : baseShare;
        }

        return shares;
    }

    private static long[] AllocateExact(long absTotal, IReadOnlyList<SplitInputDto> ordered)
    {
        var shares = new long[ordered.Count];
        long sum = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            decimal? val = ordered[i].Value;
            if (!val.HasValue || val.Value < 0m)
            {
                throw new ArgumentException(
                    $"Exact split value for AttendeeId {ordered[i].AttendeeId} must be non-negative.",
                    nameof(ordered));
            }

            if (val.Value != decimal.Truncate(val.Value))
            {
                throw new ArgumentException(
                    $"Exact split value for AttendeeId {ordered[i].AttendeeId} must be a whole number of minor units.",
                    nameof(ordered));
            }

            long units = (long)val.Value;
            shares[i] = units;
            sum += units;
        }

        if (sum != absTotal)
        {
            throw new ArgumentException(
                $"Exact split values must sum to {absTotal}, but summed to {sum}.",
                nameof(ordered));
        }

        return shares;
    }

    private static long[] AllocatePercent(long absTotal, IReadOnlyList<SplitInputDto> ordered)
    {
        var weights = new decimal[ordered.Count];
        decimal sumPct = 0m;

        for (int i = 0; i < ordered.Count; i++)
        {
            decimal? val = ordered[i].Value;
            if (!val.HasValue || val.Value < 0m)
            {
                throw new ArgumentException(
                    $"Percent split value for AttendeeId {ordered[i].AttendeeId} must be non-negative.",
                    nameof(ordered));
            }

            weights[i] = val.Value;
            sumPct += val.Value;
        }

        if (Math.Abs(sumPct - 100m) > 0.01m || sumPct <= 0m)
        {
            throw new ArgumentException(
                $"Percent split values must sum to 100.00% (±0.01%), but summed to {sumPct}%.",
                nameof(ordered));
        }

        return AllocateLargestRemainder(absTotal, weights, sumPct, ordered);
    }

    private static long[] AllocateByWeights(long absTotal, IReadOnlyList<SplitInputDto> ordered)
    {
        var weights = new decimal[ordered.Count];
        decimal totalWeight = 0m;

        for (int i = 0; i < ordered.Count; i++)
        {
            decimal? val = ordered[i].Value;
            if (!val.HasValue || val.Value <= 0m)
            {
                throw new ArgumentException(
                    $"Share weight for AttendeeId {ordered[i].AttendeeId} must be greater than zero.",
                    nameof(ordered));
            }

            weights[i] = val.Value;
            totalWeight += val.Value;
        }

        return AllocateLargestRemainder(absTotal, weights, totalWeight, ordered);
    }

    private static long[] AllocateProportionally(
        long signedBaseUsdCents,
        long[] originalShares,
        IReadOnlyList<SplitInputDto> ordered)
    {
        long absUsd = Math.Abs(signedBaseUsdCents);
        long sign = signedBaseUsdCents < 0 ? -1L : 1L;
        int count = ordered.Count;

        var weights = new decimal[count];
        decimal totalWeight = 0m;
        for (int i = 0; i < count; i++)
        {
            long absOrig = Math.Abs(originalShares[i]);
            weights[i] = absOrig;
            totalWeight += absOrig;
        }

        if (totalWeight == 0m)
        {
            if (absUsd != 0)
            {
                throw new ArgumentException("Cannot proportionally allocate non-zero USD cents when all original shares are zero.");
            }
            return new long[count];
        }

        long[] absUsdShares = AllocateLargestRemainder(absUsd, weights, totalWeight, ordered);
        var result = new long[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = absUsdShares[i] * sign;
        }

        return result;
    }

    private static long[] AllocateLargestRemainder(
        long absTotal,
        decimal[] weights,
        decimal totalWeight,
        IReadOnlyList<SplitInputDto> ordered)
    {
        int count = ordered.Count;
        var floors = new long[count];
        var remainders = new (int Index, long AttendeeId, decimal Fraction)[count];
        long floorSum = 0;

        for (int i = 0; i < count; i++)
        {
            decimal exact = absTotal * (weights[i] / totalWeight);
            long floorVal = (long)decimal.Floor(exact);
            floors[i] = floorVal;
            floorSum += floorVal;
            remainders[i] = (i, ordered[i].AttendeeId, exact - floorVal);
        }

        long remaining = absTotal - floorSum;
        if (remaining > 0)
        {
            var prioritized = remainders
                .OrderByDescending(r => r.Fraction)
                .ThenBy(r => r.AttendeeId)
                .ToList();

            for (int i = 0; i < remaining; i++)
            {
                floors[prioritized[i].Index] += 1;
            }
        }

        return floors;
    }
}
