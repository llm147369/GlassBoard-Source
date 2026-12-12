using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Collections.Generic;

public static class Matcher
{
    static byte[] Gray(Bitmap b, out int w, out int h)
    {
        w = b.Width; h = b.Height;
        var r = new Rectangle(0, 0, w, h);
        var d = b.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var buf = new byte[d.Stride * h];
        Marshal.Copy(d.Scan0, buf, 0, buf.Length);
        b.UnlockBits(d);
        var g = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * d.Stride;
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 4;
                g[y * w + x] = (byte)((buf[i + 2] * 77 + buf[i + 1] * 150 + buf[i] * 29) >> 8);
            }
        }
        return g;
    }
    static byte[] Down(byte[] src, int w, int h, int f, out int nw, out int nh)
    {
        nw = w / f; nh = h / f;
        var d = new byte[nw * nh];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
            {
                int acc = 0;
                for (int yy = 0; yy < f; yy++)
                    for (int xx = 0; xx < f; xx++)
                        acc += src[(y * f + yy) * w + (x * f + xx)];
                d[y * nw + x] = (byte)(acc / (f * f));
            }
        return d;
    }
    public static string Match(string tplPath, string tgtPath)
    {
        Bitmap tb = new Bitmap(tplPath), gb = new Bitmap(tgtPath);
        int tw, th, gw, gh;
        byte[] t0 = Gray(tb, out tw, out th), g0 = Gray(gb, out gw, out gh);
        byte[] t = Down(t0, tw, th, 4, out tw, out th);
        byte[] g = Down(g0, gw, gh, 4, out gw, out gh);
        double tmean = 0; foreach (byte v in t) tmean += v; tmean /= t.Length;
        double tstd = 0; foreach (byte v in t) tstd += (v - tmean) * (v - tmean); tstd = Math.Sqrt(tstd / t.Length);
        var best = new List<Tuple<double, int, int>>();
        for (int y = 0; y + th <= gh; y++)
            for (int x = 0; x + tw <= gw; x++)
            {
                double gm = 0; int n = tw * th;
                for (int yy = 0; yy < th; yy++)
                {
                    int row = (y + yy) * gw + x;
                    for (int xx = 0; xx < tw; xx++) gm += g[row + xx];
                }
                gm /= n;
                double gs = 0;
                for (int yy = 0; yy < th; yy++)
                {
                    int row = (y + yy) * gw + x;
                    for (int xx = 0; xx < tw; xx++) { double d0 = g[row + xx] - gm; gs += d0 * d0; }
                }
                gs = Math.Sqrt(gs / n);
                double num = 0;
                for (int yy = 0; yy < th; yy++)
                {
                    int row = (y + yy) * gw + x;
                    for (int xx = 0; xx < tw; xx++) num += (g[row + xx] - gm) * (t[yy * tw + xx] - tmean);
                }
                double ncc = (gs * tstd < 1e-6) ? 0 : num / (n * gs * tstd);
                if (best.Count < 6 || ncc > best[0].Item1)
                {
                    best.Add(Tuple.Create(ncc, x * 4, y * 4));
                    if (best.Count > 6) { best.Sort((p, q) => p.Item1.CompareTo(q.Item1)); best.RemoveAt(0); }
                }
            }
        best.Sort((p, q) => q.Item1.CompareTo(p.Item1));
        var lines = new List<string>();
        foreach (var p in best)
            lines.Add(string.Format("ncc={0:F3} at ({1},{2}) tpl={3}x{4} tgt={5}x{6}", p.Item1, p.Item2, p.Item3, tw * 4, th * 4, gw * 4, gh * 4));
        tb.Dispose(); gb.Dispose();
        return string.Join("\n", lines);
    }
}
