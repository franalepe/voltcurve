namespace VoltCurve.Core;

/// <summary>One graphics V/F point: driver index, voltage in µV, stock frequency in kHz.</summary>
public readonly record struct CurvePoint(int Index, int VoltageUv, int StockKhz);

/// <summary>Graphics V/F points in ascending voltage order; Index is the driver point index.</summary>
public sealed record StockCurve(IReadOnlyList<CurvePoint> Points);

/// <summary>One frequency offset (kHz) per <see cref="StockCurve"/> point, same order.</summary>
public sealed record CurveOffsets(IReadOnlyList<int> OffsetsKhz)
{
    /// <summary>Creates offsets of zero for <paramref name="count"/> points.</summary>
    public static CurveOffsets Zero(int count) => new(new int[count]);

    /// <summary>True if every point is within <paramref name="toleranceKhz"/> of stock (0 kHz).</summary>
    public bool IsStock(int toleranceKhz = 1000)
    {
        foreach (var o in OffsetsKhz)
            if (Math.Abs(o) > toleranceKhz) return false;
        return OffsetsKhz.Count > 0;
    }

    /// <summary>True if <paramref name="otherOffsetsKhz"/> has the same length and every point is within <paramref name="toleranceKhz"/>.</summary>
    public bool Matches(IReadOnlyList<int> otherOffsetsKhz, int toleranceKhz = 1000)
    {
        if (OffsetsKhz.Count == 0 || OffsetsKhz.Count != otherOffsetsKhz.Count) return false;
        for (var i = 0; i < OffsetsKhz.Count; i++)
            if (Math.Abs(OffsetsKhz[i] - otherOffsetsKhz[i]) > toleranceKhz) return false;
        return true;
    }
}
