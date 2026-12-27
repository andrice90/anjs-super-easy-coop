using System;
using System.Text;
using UnityEngine;

namespace DiceDragons.Couch
{
    /// <summary>
    /// QR codes for the join address: byte mode, error correction level M, versions 1 to 6 (106 bytes at most, plenty for a
    /// LAN URL). Stopping at 6 means no version information block and only one alignment pattern. Fewer modules also scan
    /// better from a sofa.
    /// </summary>
    public static class QrCode
    {
        // Index = version. All of these use equal-sized blocks at level M.
        static readonly int[] DataBytes = { 0, 16, 28, 44, 64, 86, 108 };
        static readonly int[] EcBytesPerBlock = { 0, 10, 16, 26, 18, 24, 16 };
        static readonly int[] Blocks = { 0, 1, 1, 1, 2, 2, 4 };
        const int MaxVersion = 6, QuietZone = 4;
        const int FormatLevelM = 0, FormatMask = 0x5412, FormatGenerator = 0x537;
        const int PixelsPerModule = 16, Samples = 4;
        const float CornerRadius = 0.45f;
        // SlapUI's Ink and Cream, and its Tomato darkened: a phone's camera has to read it as dark, and the real one is close to the line.
        static readonly Color32 Dark = new Color32(35, 42, 60, 255), Accent = new Color32(206, 60, 40, 255), Light = new Color32(255, 243, 214, 255);

        /// <summary>The modules, [x, y], true = dark. Null if the text doesn't fit.</summary>
        public static bool[,] Encode(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            int version = 0;
            for (int v = 1; v <= MaxVersion && version == 0; v++)
                if (bytes.Length + 2 <= DataBytes[v]) version = v; // +2: mode and length, rounded up
            if (version == 0) return null;

            byte[] codewords = Interleave(AddData(bytes, DataBytes[version]), version);
            int size = 17 + 4 * version;
            var function = new bool[size, size];
            var modules = new bool[size, size];
            DrawFunctionPatterns(modules, function, version);
            PlaceCodewords(modules, function, codewords);

            int bestMask = 0, bestScore = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                ApplyMask(modules, function, mask);
                DrawFormat(modules, mask);
                int score = Penalty(modules);
                if (score < bestScore) { bestScore = score; bestMask = mask; }
                ApplyMask(modules, function, mask); // XOR: undoes itself
            }
            ApplyMask(modules, function, bestMask);
            DrawFormat(modules, bestMask);
            return modules;
        }

        /// <summary>The code in the game's style: ink on cream, soft corners, tomato in the middle of the three big squares. Null if it doesn't fit.</summary>
        public static Texture2D EncodeTexture(string text)
        {
            var pixels = RenderPixels(text, out int full);
            if (pixels == null) return null;
            var texture = new Texture2D(full, full, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, name = "JoinQr" };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

        /// <summary>
        /// Rows from the bottom, quiet zone included. A module's corner is only rounded where it has no neighbor on either side,
        /// so joined modules stay joined and each module's center, which is what scanners read, never changes.
        /// </summary>
        public static Color32[] RenderPixels(string text, out int full)
        {
            full = 0;
            var modules = Encode(text);
            if (modules == null) return null;
            int size = modules.GetLength(0);
            full = (size + QuietZone * 2) * PixelsPerModule;
            var pixels = new Color32[full * full];
            for (int y = 0; y < full; y++)
                for (int x = 0; x < full; x++)
                {
                    int mx = x / PixelsPerModule - QuietZone, my = y / PixelsPerModule - QuietZone;
                    Color32 color = Light;
                    if (IsDark(modules, mx, my))
                    {
                        int covered = 0;
                        for (int sy = 0; sy < Samples; sy++)
                            for (int sx = 0; sx < Samples; sx++)
                            {
                                float u = (x % PixelsPerModule + (sx + 0.5f) / Samples) / PixelsPerModule;
                                float v = (y % PixelsPerModule + (sy + 0.5f) / Samples) / PixelsPerModule;
                                if (InsideRounded(modules, mx, my, u, v)) covered++;
                            }
                        color = Color32.Lerp(Light, InFinderCenter(size, mx, my) ? Accent : Dark, covered / (float)(Samples * Samples));
                    }
                    pixels[(full - 1 - y) * full + x] = color;
                }
            return pixels;
        }

        static bool IsDark(bool[,] modules, int x, int y)
        {
            int size = modules.GetLength(0);
            return x >= 0 && y >= 0 && x < size && y < size && modules[x, y];
        }

        static bool InsideRounded(bool[,] modules, int x, int y, float u, float v)
        {
            int sideX = u < 0.5f ? -1 : 1, sideY = v < 0.5f ? -1 : 1;
            if (IsDark(modules, x + sideX, y) || IsDark(modules, x, y + sideY)) return true;
            float du = sideX < 0 ? CornerRadius - u : u - (1f - CornerRadius);
            float dv = sideY < 0 ? CornerRadius - v : v - (1f - CornerRadius);
            return du <= 0f || dv <= 0f || du * du + dv * dv <= CornerRadius * CornerRadius;
        }

        static bool InFinderCenter(int size, int x, int y)
        {
            bool Near(int cx, int cy) => Math.Abs(x - cx) <= 1 && Math.Abs(y - cy) <= 1;
            return Near(3, 3) || Near(size - 4, 3) || Near(3, size - 4);
        }

        // ---------- Data ----------

        static byte[] AddData(byte[] text, int capacity)
        {
            var data = new byte[capacity];
            int bit = 0;
            void Put(int value, int count)
            {
                for (int i = count - 1; i >= 0; i--, bit++)
                    if ((value >> i & 1) != 0) data[bit >> 3] |= (byte)(0x80 >> (bit & 7));
            }
            Put(0b0100, 4); // byte mode
            Put(text.Length, 8);
            foreach (byte b in text) Put(b, 8);
            bit = Math.Min(bit + 4, capacity * 8); // terminator: those bits are already zero
            int next = (bit + 7) / 8;
            for (bool odd = false; next < capacity; next++, odd = !odd) data[next] = odd ? (byte)0x11 : (byte)0xEC;
            return data;
        }

        static byte[] Interleave(byte[] data, int version)
        {
            int blocks = Blocks[version], ecLength = EcBytesPerBlock[version], dataLength = data.Length / blocks;
            var result = new byte[data.Length + blocks * ecLength];
            var block = new byte[dataLength];
            for (int b = 0; b < blocks; b++)
            {
                Buffer.BlockCopy(data, b * dataLength, block, 0, dataLength);
                for (int i = 0; i < dataLength; i++) result[i * blocks + b] = block[i];
                byte[] ec = ReedSolomon(block, ecLength);
                for (int i = 0; i < ecLength; i++) result[data.Length + i * blocks + b] = ec[i];
            }
            return result;
        }

        /// <summary>The error correction codewords for a block of data.</summary>
        public static byte[] ReedSolomon(byte[] data, int ecLength)
        {
            // Generator: the product of (x - 2^i) for i below ecLength, leading 1 left out.
            var generator = new byte[ecLength];
            generator[ecLength - 1] = 1;
            byte root = 1;
            for (int i = 0; i < ecLength; i++)
            {
                for (int j = 0; j < ecLength; j++)
                {
                    generator[j] = Multiply(generator[j], root);
                    if (j + 1 < ecLength) generator[j] ^= generator[j + 1];
                }
                root = Multiply(root, 2);
            }
            var remainder = new byte[ecLength];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ remainder[0]);
                Buffer.BlockCopy(remainder, 1, remainder, 0, ecLength - 1);
                remainder[ecLength - 1] = 0;
                for (int i = 0; i < ecLength; i++) remainder[i] ^= Multiply(generator[i], factor);
            }
            return remainder;
        }

        static byte Multiply(byte a, byte b)
        {
            int product = 0;
            for (int i = 7; i >= 0; i--)
            {
                product = product << 1 ^ (product >> 7) * 0x11D;
                product ^= (b >> i & 1) * a;
            }
            return (byte)product;
        }

        // ---------- Modules ----------

        static void DrawFunctionPatterns(bool[,] modules, bool[,] function, int version)
        {
            int size = modules.GetLength(0);
            void Set(int x, int y, bool dark)
            {
                modules[x, y] = dark;
                function[x, y] = true;
            }

            for (int i = 0; i < size; i++)
            {
                Set(6, i, i % 2 == 0);
                Set(i, 6, i % 2 == 0);
            }
            void Finder(int cx, int cy)
            {
                for (int dy = -4; dy <= 4; dy++)
                    for (int dx = -4; dx <= 4; dx++)
                    {
                        int x = cx + dx, y = cy + dy;
                        int distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        if (x >= 0 && y >= 0 && x < size && y < size) Set(x, y, distance != 2 && distance != 4);
                    }
            }
            Finder(3, 3);
            Finder(size - 4, 3);
            Finder(3, size - 4);
            if (version >= 2)
            {
                int c = 4 * version + 10;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        Set(c + dx, c + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
            // The format bits' places, so the data goes around them. DrawFormat fills them in.
            for (int i = 0; i < 9; i++) if (i != 6) { Set(8, i, false); Set(i, 8, false); }
            for (int i = 0; i < 8; i++) Set(size - 1 - i, 8, false);
            for (int i = 0; i < 7; i++) Set(8, size - 1 - i, false);
            Set(8, size - 8, true); // always dark
        }

        static void PlaceCodewords(bool[,] modules, bool[,] function, byte[] codewords)
        {
            int size = modules.GetLength(0), bit = 0, total = codewords.Length * 8;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5; // the timing column
                for (int step = 0; step < size; step++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = (right + 1 & 2) == 0;
                        int y = upward ? size - 1 - step : step;
                        if (function[x, y]) continue;
                        // Past the last codeword are the remainder bits, always zero.
                        if (bit < total) modules[x, y] = (codewords[bit >> 3] >> (7 - (bit & 7)) & 1) != 0;
                        bit++;
                    }
                }
            }
        }

        static void ApplyMask(bool[,] modules, bool[,] function, int mask)
        {
            int size = modules.GetLength(0);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (!function[x, y] && MaskHit(mask, x, y)) modules[x, y] = !modules[x, y];
        }

        static bool MaskHit(int mask, int x, int y)
        {
            switch (mask)
            {
                case 0: return (x + y) % 2 == 0;
                case 1: return y % 2 == 0;
                case 2: return x % 3 == 0;
                case 3: return (x + y) % 3 == 0;
                case 4: return (x / 3 + y / 2) % 2 == 0;
                case 5: return x * y % 2 + x * y % 3 == 0;
                case 6: return (x * y % 2 + x * y % 3) % 2 == 0;
                default: return ((x + y) % 2 + x * y % 3) % 2 == 0;
            }
        }

        /// <summary>The level and mask, twice, in the places scanners read them.</summary>
        static void DrawFormat(bool[,] modules, int mask)
        {
            int size = modules.GetLength(0);
            int value = FormatLevelM << 3 | mask;
            int remainder = value;
            for (int i = 0; i < 10; i++) remainder = remainder << 1 ^ (remainder >> 9) * FormatGenerator;
            int bits = (value << 10 | remainder) ^ FormatMask;
            bool Bit(int i) => (bits >> i & 1) != 0;

            for (int i = 0; i < 6; i++) modules[8, i] = Bit(i);
            modules[8, 7] = Bit(6);
            modules[8, 8] = Bit(7);
            modules[7, 8] = Bit(8);
            for (int i = 9; i < 15; i++) modules[14 - i, 8] = Bit(i);

            for (int i = 0; i < 8; i++) modules[size - 1 - i, 8] = Bit(i);
            for (int i = 8; i < 15; i++) modules[8, size - 15 + i] = Bit(i);
        }

        /// <summary>The standard's scoring: how hard a mask makes the code to read. Lower is better.</summary>
        static int Penalty(bool[,] modules)
        {
            int size = modules.GetLength(0), score = 0, darkCount = 0;
            for (int a = 0; a < size; a++)
            {
                score += LinePenalty(modules, a, true) + LinePenalty(modules, a, false);
                for (int b = 0; b < size; b++)
                {
                    if (modules[a, b]) darkCount++;
                    if (a + 1 < size && b + 1 < size && modules[a, b] == modules[a + 1, b] && modules[a, b] == modules[a, b + 1] && modules[a, b] == modules[a + 1, b + 1])
                        score += 3;
                }
            }
            int percent = darkCount * 100 / (size * size);
            score += Math.Abs(percent - 50) / 5 * 10;
            return score;
        }

        static int LinePenalty(bool[,] modules, int line, bool isRow)
        {
            int size = modules.GetLength(0), score = 0, run = 0, pattern = 0;
            bool last = false;
            for (int i = 0; i < size; i++)
            {
                bool dark = isRow ? modules[i, line] : modules[line, i];
                if (i > 0 && dark == last)
                {
                    run++;
                    if (run == 5) score += 3;
                    else if (run > 5) score++;
                }
                else run = 1;
                last = dark;
                // Looks like a finder pattern: 1011101 with four light modules on either side.
                pattern = (pattern << 1 | (dark ? 1 : 0)) & 0x7FF;
                if (i >= 10 && (pattern == 0b10111010000 || pattern == 0b00001011101)) score += 40;
            }
            return score;
        }
    }
}
