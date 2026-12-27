using Unity.Netcode;

namespace SlapSoccer.Net
{
    /// <summary>Who runs gameplay rules: the server when networked, otherwise the local game.</summary>
    public static class NetAuthority
    {
        static double pausedAt, pausedFor;

        public static bool IsNetworked
        {
            get
            {
                var nm = NetworkManager.Singleton;
                return nm != null && nm.IsListening;
            }
        }

        public static bool IsAuthority => !IsNetworked || NetworkManager.Singleton.IsServer;

        /// <summary>A BOT MATCH's pause menu is up: game time and sound are stopped.</summary>
        public static bool Paused { get; private set; }

        /// <summary>Shared clock: server time when networked (same on all peers), else local time. Holds still through a pause.</summary>
        public static double Now => IsNetworked ? (Paused ? pausedAt : ServerNow) - pausedFor : UnityEngine.Time.timeAsDouble;

        static double ServerNow => NetworkManager.Singleton.ServerTime.Time;

        /// <summary>
        /// A session with nobody else in it (BOT MATCH) can stop the game. NGO's clock runs on real time, so the shared clock has
        /// to be held back separately, since the match's events, the intro and the minigames all run off it.
        /// </summary>
        public static void SetPaused(bool paused)
        {
            if (paused == Paused || !IsNetworked) return;
            if (paused) pausedAt = ServerNow;
            else pausedFor += ServerNow - pausedAt;
            Paused = paused;
            ApplyPause();
        }

        /// <summary>The session's over: running again, and the next one's clock starts clean.</summary>
        public static void ClearPause()
        {
            pausedFor = 0;
            if (!Paused) return;
            Paused = false;
            ApplyPause();
        }

        static void ApplyPause()
        {
            UnityEngine.Time.timeScale = Paused ? 0f : 1f;
            UnityEngine.AudioListener.pause = Paused;
        }
    }
}
