using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace Assist;

/// "Changes only" screenshots after actions (settings.screenGrid): the new screen is compared with the previous one in
/// an N×N grid of cells; only the cells that changed are sent (merged into a few rectangles, at full resolution), or
/// nothing at all when nothing changed. Typing in a field or opening a menu then costs a few hundred tokens instead of a
/// whole screenshot. A full screenshot is still sent when much changed, the monitor or size differs, the previous one
/// is old, or after a few changes-only ones in a row (so the agent's picture never drifts far from a real one).
static class ScreenDiff
{
    public const int MaxRegions = 4, MaxChain = 3;
    public const double MaxChangedShare = 0.4;   // more than this of the screen changed: send it whole

    // Rough image costs (the API scales an image to at most ~1.15 megapixels; ~750 pixels per token). Changed areas
    // are sent sharp, so big ones on a big screen can cost more than the whole screenshot: then it goes whole.
    const double PxPerToken = 750, MaxImagePx = 1_150_000;

    /// What the changed areas cost: each at full resolution (capped like any image), plus the small overview.
    public static double RegionTokens(IEnumerable<Rectangle> regions) =>
        regions.Sum(r => Math.Min((double)r.Width * r.Height, MaxImagePx) / PxPerToken) + 100;

    /// What a whole screenshot costs: perfect sight sends the screen (capped) plus a sharp crop around the pointer;
    /// blurry sends a small screen plus the crop.
    public static double FullTokens(int width, int height, bool blurry) =>
        (blurry ? 640.0 * 360 : Math.Min((double)width * height, MaxImagePx)) / PxPerToken + 1000;
    const int Threshold = 28;                     // per-channel difference that counts as a changed pixel
    const int Step = 1;                           // every pixel: a typed "." or a 1-px stroke must not be missed
    const int MinHits = 2;                        // changed pixels a cell needs (a single stray pixel is noise)

    /// The changed cells (pixel rectangles relative to the bitmap), or null when the images can't be compared.
    public static List<Rectangle>? ChangedCells(Bitmap before, Bitmap after, int grid)
    {
        var idx = ChangedIndexes(before, after, grid);
        if (idx == null) return null;
        int w = after.Width, h = after.Height;
        return idx.Select(i => { int gx = i % grid, gy = i / grid; return Rectangle.FromLTRB(gx * w / grid, gy * h / grid, (gx + 1) * w / grid, (gy + 1) * h / grid); }).ToList();
    }

    /// A capture that is one flat colour: a window that doesn't draw for PrintWindow (GPU or protected content comes
    /// out black). Reads a sample of pixels in place (no copy of the frame); 99.5% of them exactly one colour counts.
    public static bool Blank(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var counts = new Dictionary<int, int>();
            int total = 0;
            int stepX = Math.Max(1, bmp.Width / 160), stepY = Math.Max(1, bmp.Height / 120);
            for (int y = 0; y < bmp.Height; y += stepY)
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    int px = Marshal.ReadInt32(data.Scan0, y * data.Stride + x * 4) & 0xFFFFFF;
                    counts[px] = counts.GetValueOrDefault(px) + 1;
                    total++;
                }
            return total > 0 && counts.Values.Max() >= total * 0.995;
        }
        finally { bmp.UnlockBits(data); }
    }

    /// The indexes (row * grid + column) of the cells that changed, or null when the images can't be compared.
    public static List<int>? ChangedIndexes(Bitmap before, Bitmap after, int grid)
    {
        if (grid < 1 || before.Width != after.Width || before.Height != after.Height) return null;
        int w = after.Width, h = after.Height;
        var a = Pixels(before);
        var b = Pixels(after);
        int stride = w * 4;
        var changed = new List<int>();
        for (int gy = 0; gy < grid; gy++)
        for (int gx = 0; gx < grid; gx++)
        {
            int x0 = gx * w / grid, x1 = (gx + 1) * w / grid, y0 = gy * h / grid, y1 = (gy + 1) * h / grid;
            int hits = 0;
            int need = Math.Min(MinHits, Math.Max(1, (x1 - x0) * (y1 - y0)));   // a one-pixel cell changes with one pixel
            for (int y = y0; y < y1 && hits < need; y += Step)
            {
                int row = y * stride;
                for (int x = x0; x < x1; x += Step)
                {
                    int i = row + x * 4;
                    if (Math.Abs(a[i] - b[i]) > Threshold || Math.Abs(a[i + 1] - b[i + 1]) > Threshold || Math.Abs(a[i + 2] - b[i + 2]) > Threshold)
                        if (++hits >= need) break;
                }
            }
            if (hits >= need && need > 0 && x1 > x0 && y1 > y0) changed.Add(gy * grid + gx);
        }
        return changed;
    }

    /// Neighbouring changed cells merged into rectangles; more than MaxRegions become their common bounding box.
    public static List<Rectangle> Merge(List<Rectangle> cells)
    {
        var groups = new List<Rectangle>();
        var left = cells.ToList();
        while (left.Count > 0)
        {
            var box = left[0];
            left.RemoveAt(0);
            bool grew = true;
            while (grew)
            {
                grew = false;
                for (int i = left.Count - 1; i >= 0; i--)
                {
                    var touch = Rectangle.Inflate(box, 1, 1);
                    if (!touch.IntersectsWith(left[i])) continue;
                    box = Rectangle.Union(box, left[i]);
                    left.RemoveAt(i);
                    grew = true;
                }
            }
            groups.Add(box);
        }
        // a group closed early can sit inside a later group's box: merge until no two regions overlap
        for (bool again = true; again; )
        {
            again = false;
            for (int i = 0; i < groups.Count && !again; i++)
                for (int j = i + 1; j < groups.Count && !again; j++)
                    if (groups[i].IntersectsWith(groups[j]))
                    {
                        groups[i] = Rectangle.Union(groups[i], groups[j]);
                        groups.RemoveAt(j);
                        again = true;
                    }
        }
        if (groups.Count > MaxRegions) groups = new() { groups.Aggregate(Rectangle.Union) };
        return groups;
    }

    static byte[] Pixels(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buf = new byte[bmp.Width * bmp.Height * 4];
            for (int y = 0; y < bmp.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * bmp.Width * 4, bmp.Width * 4);
            return buf;
        }
        finally { bmp.UnlockBits(data); }
    }
}
