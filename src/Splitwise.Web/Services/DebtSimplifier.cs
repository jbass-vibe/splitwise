using System.Numerics;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed record DebtParticipant(
    long AttendeeId,
    string FullName,
    string? PaymentHandle,
    long NetUsdCents);

public sealed class DebtSimplifier
{
    private const int ExactBitmaskLimit = 16;

    public IReadOnlyList<SuggestedTransferDto> Simplify(IReadOnlyList<DebtParticipant> participants)
    {
        ArgumentNullException.ThrowIfNull(participants);

        // Aggregate by AttendeeId in case duplicates are passed, and drop zero balances.
        var nonZero = participants
            .GroupBy(p => p.AttendeeId)
            .Select(g =>
            {
                var first = g.First();
                long sum = g.Sum(x => x.NetUsdCents);
                return new DebtParticipant(first.AttendeeId, first.FullName, first.PaymentHandle, sum);
            })
            .Where(p => p.NetUsdCents != 0)
            .OrderBy(p => p.AttendeeId)
            .ToList();

        if (nonZero.Count == 0)
        {
            return [];
        }

        long totalNet = nonZero.Sum(p => p.NetUsdCents);
        if (totalNet != 0)
        {
            throw new InvalidOperationException(
                $"Zero-sum invariant violated: net balances sum to {totalNet} cents instead of 0.");
        }

        List<SuggestedTransferDto> transfers = nonZero.Count <= ExactBitmaskLimit
            ? SolveExactBitmask(nonZero)
            : SolveExactPairPlusGreedy(nonZero);

        return transfers
            .OrderByDescending(t => t.AmountUsdCents)
            .ThenBy(t => t.FromAttendeeId)
            .ThenBy(t => t.ToAttendeeId)
            .ToList();
    }

    public IReadOnlyList<SuggestedTransferDto> Simplify(IReadOnlyList<AttendeeBalanceDto> balances)
    {
        ArgumentNullException.ThrowIfNull(balances);

        var participants = balances
            .Select(b => new DebtParticipant(b.AttendeeId, b.FullName, b.PaymentHandle, b.NetBalanceUsdCents))
            .ToList();

        return Simplify(participants);
    }

    private static List<SuggestedTransferDto> SolveExactBitmask(List<DebtParticipant> participants)
    {
        int m = participants.Count;
        int totalMasks = 1 << m;

        var subsetSum = new long[totalMasks];
        var dp = new int[totalMasks];
        var parentSubmask = new int[totalMasks];
        Array.Fill(dp, -1);

        for (int mask = 1; mask < totalMasks; mask++)
        {
            int lsb = mask & -mask;
            int bitIndex = BitOperations.TrailingZeroCount((uint)lsb);
            subsetSum[mask] = subsetSum[mask ^ lsb] + participants[bitIndex].NetUsdCents;

            if (subsetSum[mask] != 0)
            {
                continue;
            }

            dp[mask] = 1;
            parentSubmask[mask] = mask;

            int maxPossibleSubsets = BitOperations.PopCount((uint)mask) / 2;
            if (maxPossibleSubsets <= 1)
            {
                continue;
            }

            for (int sub = (mask - 1) & mask; sub > 0; sub = (sub - 1) & mask)
            {
                if (dp[sub] <= 0)
                {
                    continue;
                }

                int complement = mask ^ sub;
                if (dp[complement] <= 0)
                {
                    continue;
                }

                int candidate = dp[sub] + dp[complement];
                if (candidate > dp[mask])
                {
                    dp[mask] = candidate;
                    parentSubmask[mask] = sub;

                    if (dp[mask] == maxPossibleSubsets)
                    {
                        break;
                    }
                }
            }
        }

        // Reconstruct disjoint minimal zero-sum subsets
        var atomicSubsets = new List<int>();
        var stack = new Stack<int>();
        stack.Push(totalMasks - 1);

        while (stack.Count > 0)
        {
            int cur = stack.Pop();
            int sub = parentSubmask[cur];
            if (sub == cur)
            {
                atomicSubsets.Add(cur);
            }
            else
            {
                stack.Push(sub);
                stack.Push(cur ^ sub);
            }
        }

        var transfers = new List<SuggestedTransferDto>();
        foreach (int subsetMask in atomicSubsets)
        {
            var subsetParticipants = new List<DebtParticipant>();
            for (int i = 0; i < m; i++)
            {
                if ((subsetMask & (1 << i)) != 0)
                {
                    subsetParticipants.Add(participants[i]);
                }
            }

            SettleGreedy(subsetParticipants, transfers);
        }

        return transfers;
    }

    private static List<SuggestedTransferDto> SolveExactPairPlusGreedy(List<DebtParticipant> participants)
    {
        var transfers = new List<SuggestedTransferDto>();

        var debtors = participants
            .Where(p => p.NetUsdCents < 0)
            .Select(p => new MutableBalance(p.AttendeeId, p.FullName, p.PaymentHandle, -p.NetUsdCents))
            .OrderByDescending(d => d.RemainingCents)
            .ThenBy(d => d.AttendeeId)
            .ToList();

        var creditors = participants
            .Where(p => p.NetUsdCents > 0)
            .Select(p => new MutableBalance(p.AttendeeId, p.FullName, p.PaymentHandle, p.NetUsdCents))
            .OrderByDescending(c => c.RemainingCents)
            .ThenBy(c => c.AttendeeId)
            .ToList();

        // Phase 1: Exact equal-and-opposite 1-transfer eliminations
        for (int i = 0; i < debtors.Count; i++)
        {
            var debtor = debtors[i];
            if (debtor.RemainingCents == 0)
            {
                continue;
            }

            MutableBalance? exactCreditor = creditors
                .Where(c => c.RemainingCents == debtor.RemainingCents)
                .OrderBy(c => c.AttendeeId)
                .FirstOrDefault();

            if (exactCreditor is not null)
            {
                long amount = debtor.RemainingCents;
                transfers.Add(new SuggestedTransferDto(
                    debtor.AttendeeId,
                    debtor.FullName,
                    exactCreditor.AttendeeId,
                    exactCreditor.FullName,
                    exactCreditor.PaymentHandle,
                    amount));

                debtor.RemainingCents = 0;
                exactCreditor.RemainingCents = 0;
            }
        }

        // Phase 2: Greedy largest-debtor to largest-creditor for remaining balances
        var remainingDebtors = debtors.Where(d => d.RemainingCents > 0).ToList();
        var remainingCreditors = creditors.Where(c => c.RemainingCents > 0).ToList();
        SettleGreedyMutable(remainingDebtors, remainingCreditors, transfers);

        return transfers;
    }

    private static void SettleGreedy(List<DebtParticipant> subset, List<SuggestedTransferDto> transfers)
    {
        var debtors = subset
            .Where(p => p.NetUsdCents < 0)
            .Select(p => new MutableBalance(p.AttendeeId, p.FullName, p.PaymentHandle, -p.NetUsdCents))
            .ToList();

        var creditors = subset
            .Where(p => p.NetUsdCents > 0)
            .Select(p => new MutableBalance(p.AttendeeId, p.FullName, p.PaymentHandle, p.NetUsdCents))
            .ToList();

        SettleGreedyMutable(debtors, creditors, transfers);
    }

    private static void SettleGreedyMutable(
        List<MutableBalance> debtors,
        List<MutableBalance> creditors,
        List<SuggestedTransferDto> transfers)
    {
        while (true)
        {
            MutableBalance? debtor = debtors
                .Where(d => d.RemainingCents > 0)
                .OrderByDescending(d => d.RemainingCents)
                .ThenBy(d => d.AttendeeId)
                .FirstOrDefault();

            MutableBalance? creditor = creditors
                .Where(c => c.RemainingCents > 0)
                .OrderByDescending(c => c.RemainingCents)
                .ThenBy(c => c.AttendeeId)
                .FirstOrDefault();

            if (debtor is null || creditor is null)
            {
                break;
            }

            long amount = Math.Min(debtor.RemainingCents, creditor.RemainingCents);
            transfers.Add(new SuggestedTransferDto(
                debtor.AttendeeId,
                debtor.FullName,
                creditor.AttendeeId,
                creditor.FullName,
                creditor.PaymentHandle,
                amount));

            debtor.RemainingCents -= amount;
            creditor.RemainingCents -= amount;
        }
    }

    private sealed class MutableBalance(long attendeeId, string fullName, string? paymentHandle, long remainingCents)
    {
        public long AttendeeId { get; } = attendeeId;
        public string FullName { get; } = fullName;
        public string? PaymentHandle { get; } = paymentHandle;
        public long RemainingCents { get; set; } = remainingCents;
    }
}
