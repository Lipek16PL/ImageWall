using System;
using UnityEngine;

namespace ImageWall
{
    /// <summary>
    /// Mały dekoder GIF (LZW, tabele kolorów, przezroczystość, przeplot, disposal).
    /// Dzięki niemu plugin sam czyta .gif - nie trzeba rozbijać na klatki.
    /// </summary>
    public static class GifDecoder
    {
        /// <summary>
        /// Dekoduje GIF. Dla każdej klatki wywołuje onFrame(piksele_od_góry, szerokość, wysokość, opóźnienie_w_sekundach).
        /// Bufor pikseli jest współdzielony - odbiorca musi go skopiować/przetworzyć od razu.
        /// </summary>
        public static bool Decode(byte[] b, int maxFrames, Action<Color32[], int, int, float> onFrame)
        {
            if (b == null || b.Length < 13 || b[0] != 'G' || b[1] != 'I' || b[2] != 'F') return false;

            int p = 6;
            int W = b[p] | (b[p + 1] << 8);
            int H = b[p + 2] | (b[p + 3] << 8);
            int flags = b[p + 4];
            p += 7;
            if (W <= 0 || H <= 0 || W > 4096 || H > 4096) return false;

            byte[] gct = null;
            if ((flags & 0x80) != 0)
            {
                int n = 3 * (1 << ((flags & 7) + 1));
                gct = new byte[n];
                Array.Copy(b, p, gct, 0, n);
                p += n;
            }

            var canvas = new Color32[W * H];
            var prevCanvas = new Color32[W * H];
            int disposal = 0, trans = -1, delayCs = 10, count = 0;

            try
            {
            while (p < b.Length)
            {
                byte t = b[p++];
                if (t == 0x3B) break;

                if (t == 0x21)
                {
                    byte label = b[p++];
                    if (label == 0xF9)
                    {
                        int f = b[p + 1];
                        delayCs = b[p + 2] | (b[p + 3] << 8);
                        disposal = (f >> 2) & 7;
                        trans = (f & 1) != 0 ? b[p + 4] : -1;
                    }
                    while (true)
                    {
                        int sz = b[p++];
                        if (sz == 0) break;
                        p += sz;
                    }
                }
                else if (t == 0x2C)
                {
                    int l = b[p] | (b[p + 1] << 8);
                    int tp = b[p + 2] | (b[p + 3] << 8);
                    int w = b[p + 4] | (b[p + 5] << 8);
                    int h = b[p + 6] | (b[p + 7] << 8);
                    int f = b[p + 8];
                    p += 9;

                    byte[] ct = gct;
                    if ((f & 0x80) != 0)
                    {
                        int n = 3 * (1 << ((f & 7) + 1));
                        ct = new byte[n];
                        Array.Copy(b, p, ct, 0, n);
                        p += n;
                    }
                    bool interlaced = (f & 0x40) != 0;
                    int minCode = b[p++];

                    // zbierz sub-bloki danych
                    int start = p, total = 0;
                    while (true)
                    {
                        int sz = b[p++];
                        if (sz == 0) break;
                        total += sz;
                        p += sz;
                    }
                    var data = new byte[total];
                    int q = start, di = 0;
                    while (true)
                    {
                        int sz = b[q++];
                        if (sz == 0) break;
                        Array.Copy(b, q, data, di, sz);
                        q += sz; di += sz;
                    }

                    byte[] idx = Lzw(data, minCode, w * h);

                    if (interlaced)
                    {
                        var rows = new int[h];
                        int r = 0;
                        int[] starts = { 0, 4, 2, 1 };
                        int[] steps = { 8, 8, 4, 2 };
                        for (int pass = 0; pass < 4; pass++)
                            for (int y = starts[pass]; y < h; y += steps[pass]) rows[y] = r++;

                        var idx2 = new byte[w * h];
                        for (int y = 0; y < h; y++)
                            Array.Copy(idx, rows[y] * w, idx2, y * w, w);
                        idx = idx2;
                    }

                    if (disposal == 3) Array.Copy(canvas, prevCanvas, canvas.Length);

                    if (ct != null)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            int cy = tp + y;
                            if (cy >= H) break;
                            for (int x = 0; x < w; x++)
                            {
                                int cx = l + x;
                                if (cx >= W) break;
                                int ci = idx[y * w + x];
                                if (ci == trans) continue;
                                if (ci * 3 + 2 >= ct.Length) continue;
                                canvas[cy * W + cx] = new Color32(ct[ci * 3], ct[ci * 3 + 1], ct[ci * 3 + 2], 255);
                            }
                        }
                    }

                    float delay = delayCs <= 1 ? 0.1f : delayCs / 100f;
                    onFrame(canvas, W, H, delay);
                    count++;

                    if (disposal == 2)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            int cy = tp + y;
                            if (cy >= H) break;
                            for (int x = 0; x < w; x++)
                            {
                                int cx = l + x;
                                if (cx >= W) break;
                                canvas[cy * W + cx] = new Color32(0, 0, 0, 0);
                            }
                        }
                    }
                    else if (disposal == 3)
                    {
                        Array.Copy(prevCanvas, canvas, canvas.Length);
                    }

                    disposal = 0; trans = -1; delayCs = 10;
                    if (count >= maxFrames) break;
                }
                else
                {
                    break; // uszkodzony plik
                }
            }
            }
            catch (IndexOutOfRangeException)
            {
                // ucięty/uszkodzony plik: zostają klatki, które udało się odczytać
            }
            return count > 0;
        }

        private static byte[] Lzw(byte[] data, int minCode, int npix)
        {
            int clear = 1 << minCode, eoi = clear + 1;
            int codeSize = minCode + 1, next = eoi + 1;
            var prefix = new int[4096];
            var suffix = new byte[4096];
            for (int i = 0; i < clear && i < 4096; i++) suffix[i] = (byte)i;

            var stack = new byte[4097];
            var output = new byte[npix];
            int oi = 0, bitbuf = 0, bits = 0, pos = 0, old = -1, first = 0;

            while (oi < npix)
            {
                while (bits < codeSize)
                {
                    if (pos >= data.Length) return output;
                    bitbuf |= data[pos++] << bits;
                    bits += 8;
                }
                int code = bitbuf & ((1 << codeSize) - 1);
                bitbuf >>= codeSize;
                bits -= codeSize;

                if (code == clear) { codeSize = minCode + 1; next = eoi + 1; old = -1; continue; }
                if (code == eoi) break;

                if (old == -1)
                {
                    output[oi++] = suffix[code];
                    old = code; first = code;
                    continue;
                }

                int inCode = code, sp = 0;
                if (code >= next) { stack[sp++] = (byte)first; code = old; }
                while (code >= clear)
                {
                    if (sp >= 4096) return output;
                    stack[sp++] = suffix[code];
                    code = prefix[code];
                }
                first = suffix[code];
                stack[sp++] = (byte)first;

                if (next < 4096)
                {
                    prefix[next] = old;
                    suffix[next] = (byte)first;
                    next++;
                    if (next == (1 << codeSize) && codeSize < 12) codeSize++;
                }
                old = inCode;

                while (sp > 0 && oi < npix) output[oi++] = stack[--sp];
            }
            return output;
        }
    }
}
