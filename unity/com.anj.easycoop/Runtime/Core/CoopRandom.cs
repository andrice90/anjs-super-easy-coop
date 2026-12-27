namespace EasyCoop
{
    /// <summary>
    /// Seeded random numbers that come out the same on every PC and runtime (xorshift128+). Use it for anything the
    /// rules depend on in a turn-based game; keep the engine's own random for sparks and screen shake.
    /// </summary>
    public sealed class CoopRandom
    {
        ulong a, b;

        public CoopRandom(uint seed)
        {
            ulong s = seed;
            a = Mix(ref s);
            b = Mix(ref s);
            if (a == 0 && b == 0) b = 1;
        }

        static ulong Mix(ref ulong s)
        {
            unchecked
            {
                s += 0x9E3779B97F4A7C15UL;
                ulong z = s;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        public ulong Next()
        {
            unchecked
            {
                ulong x = a, y = b;
                a = y;
                x ^= x << 23;
                b = x ^ y ^ (x >> 17) ^ (y >> 26);
                return b + y;
            }
        }

        /// <summary>From min up to, not including, max.</summary>
        public int Range(int min, int max) => max <= min ? min : min + (int)(Next() % (ulong)((long)max - min));

        /// <summary>From 0 up to, not including, 1.</summary>
        public double Value() => (Next() >> 11) * (1.0 / (1UL << 53));

        /// <summary>For the desync check: equal on two PCs only if they've drawn the same numbers.</summary>
        public uint Hash() => unchecked((uint)(a ^ (a >> 32) ^ b ^ (b >> 32)));
    }

    /// <summary>FNV-1a over whole ints: build the state hash for the desync check with it.</summary>
    public struct CoopHash
    {
        uint h;
        bool started;

        public CoopHash Add(int v)
        {
            unchecked
            {
                if (!started) { h = 2166136261; started = true; }
                h = (h ^ (uint)v) * 16777619;
            }
            return this;
        }

        public uint Value => started ? h : 2166136261;
    }
}
