using System;
using System.Numerics;

namespace BoneCensor;

/// Roughly how many different things were added, without keeping any of
/// them (HyperLogLog). Each thing is given as a 64-bit hash; only one small
/// number from it is kept, in one of 2^bits slots, so what was added can't
/// be read back or checked against. Adding the same thing again changes
/// nothing. Exact or nearly so for small counts (linear counting), within
/// about 1.04 / sqrt(2^bits) for large ones: 1.6% at 12 bits, in 4 KB.
internal sealed class DistinctCount
{
    private readonly byte[] slots;
    private readonly int bits;

    public DistinctCount(int bits = 12)
    {
        if (bits is < 4 or > 16) throw new ArgumentOutOfRangeException(nameof(bits));
        this.bits = bits;
        slots = new byte[1 << bits];
    }

    public void Add(ulong hash)
    {
        var slot = (int)(hash >> (64 - bits));
        var rest = hash << bits;
        // Position of the first 1 bit in what's left, 1-based; all zero
        // counts as one past the end.
        var rank = (byte)(rest == 0 ? 64 - bits + 1 : BitOperations.LeadingZeroCount(rest) + 1);
        if (rank > slots[slot]) slots[slot] = rank;
    }

    public int Count()
    {
        var m = (double)slots.Length;
        var sum = 0.0;
        var empty = 0;
        foreach (var s in slots)
        {
            sum += Math.Pow(2, -s);
            if (s == 0) empty++;
        }

        var alpha = 0.7213 / (1 + 1.079 / m);
        var estimate = alpha * m * m / sum;

        // Few things added: count by the empty slots instead, which is
        // far more exact there.
        if (estimate <= 2.5 * m && empty > 0) estimate = m * Math.Log(m / empty);
        return (int)Math.Round(estimate);
    }

    public string Save() => Convert.ToBase64String(slots);

    /// The count saved by Save, or an empty one when it isn't one of this size.
    public static DistinctCount Load(string? saved, int bits = 12)
    {
        var c = new DistinctCount(bits);
        if (string.IsNullOrEmpty(saved)) return c;
        try
        {
            var bytes = Convert.FromBase64String(saved);
            if (bytes.Length == c.slots.Length)
                for (var i = 0; i < bytes.Length; i++)
                    c.slots[i] = Math.Min(bytes[i], (byte)(64 - bits + 1));
        }
        catch (FormatException)
        {
        }

        return c;
    }
}
