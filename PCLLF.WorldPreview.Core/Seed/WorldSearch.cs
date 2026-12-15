// SPDX-License-Identifier: MPL-2.0
#nullable enable
using static PCLLF.WorldPreview.Core.CubiomesBridge;
namespace PCLLF.WorldPreview.Core;

/// <summary>Expanding, bounded search. Results of a coarse biome sample are refined on the block grid before use.</summary>
public sealed partial class SeedWorldSource
{
    public static bool InDimension(int type, WorldDimension dim) => dim switch
    {
        WorldDimension.Nether => type is 12 or 18 or 19,
        WorldDimension.End => type is 20 or 21 or 22,
        _ => type is >= 1 and <= 25 and not (12 or 18 or 19 or 20 or 21 or 22)
    };
    public async Task<WorldFeaturePin?> FindStructureAsync(WorldDimension dim, int x, int z, int type, CancellationToken ct)
    {
        if (!InDimension(type, dim)) return null;
        WorldFeaturePin? best = null;
        long nearest = long.MaxValue;
        for (int r = 64; r <= 16384; r *= 2)
        {
            ct.ThrowIfCancellationRequested();
            var pins = await QueryFeaturesAsync(dim, x - r, z - r, x + r, z + r, new([type], 256), ct).ConfigureAwait(false);
            foreach (var p in pins)
            {
                long d = Distance(p.X, p.Z, x, z);
                if (d < nearest) { nearest = d; best = p; }
            }
            if (nearest <= (long)r * r) break;
        }
        return best;
    }

    public Task<WorldFeaturePin?> FindBiomeAsync(WorldDimension dim, int x, int z, int slice, string biome, CancellationToken ct) =>
        Task.Run<WorldFeaturePin?>(() =>
        {
            using var lease = pool.Rent(dim, ct);
            var g = lease.Handle;
            int id = Array.IndexOf(pool.Names(g), BiomeKey.Short(biome));
            if (id < 0) return null;
            int y = BiomeY(dim, slice);
            int[] ids = new int[128 * 128], pixels = new int[128 * 128];
            WorldFeaturePin? best = null;
            long nearest = long.MaxValue;
            void Sample(int centerX, int centerZ, int scale, int radius)
            {
                int cx = (int)Math.Floor((double)centerX / scale), cz = (int)Math.Floor((double)centerZ / scale);
                int side = radius * 2;
                ct.ThrowIfCancellationRequested();
                if (pcl_cb_sample_biomes(g, scale, cx - radius, y, cz - radius, side, side, ids, pixels) == 0) return;
                for (int i = 0; i < side * side; i++)
                {
                    if (ids[i] != id) continue;
                    int sx = (cx - radius + i % side) * scale, sz = (cz - radius + i / side) * scale;
                    if (Math.Abs(sx) > 29999984 || Math.Abs(sz) > 29999984) continue;
                    long d = Distance(x, z, sx, sz);
                    if (d >= nearest) continue;
                    best = new(sx, sz, biome, -2);
                    nearest = d;
                }
            }
            foreach (int scale in new[] { 1, 4, 16, 64 })
            {
                Sample(x, z, scale, 64);
                if (best != null) break;
            }
            if (best is { } coarse)
            {
                best = null; nearest = long.MaxValue;
                Sample(coarse.X, coarse.Z, 1, 64);
            }
            return best;
        }, ct);
    static long Distance(int x, int z, int x2, int z2)
    {
        long dx = (long)x - x2, dz = (long)z - z2;
        return dx * dx + dz * dz;
    }
}
