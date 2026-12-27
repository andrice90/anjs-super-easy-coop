using System;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>
    /// Start a build straight into co-op, so two copies on one PC can test it with nobody clicking:
    ///   Game.exe -coop-host-lan -coop-autostart 2       host, join, and start once 2 players are in
    ///   Game.exe -coop-join-lan 127.0.0.1               join, and get ready
    ///   Game.exe -coop-couch -coop-bots 3 -coop-autostart 3
    /// </summary>
    sealed class CoopTestFlags : MonoBehaviour
    {
        int startAt;
        bool joins, on;

        void Start()
        {
            string[] args = Environment.GetCommandLineArgs();
            string After(string flag) { int i = Array.IndexOf(args, flag); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
            bool Has(string flag) => Array.IndexOf(args, flag) >= 0;
            string error = "";
            if (Has("-coop-host-lan")) { on = joins = true; Coop.HostLan(out error); }
            if (Has("-coop-join-lan")) { on = joins = true; Coop.JoinLan(After("-coop-join-lan") ?? "127.0.0.1", out error); }
            if (Has("-coop-couch")) { on = true; Coop.OpenPhones(); }
            int.TryParse(After("-coop-bots"), out int bots);
            for (int i = 0; i < bots; i++) { on = true; Coop.Session.AddBot(); }
            int.TryParse(After("-coop-autostart"), out startAt);
            if (error.Length > 0) Debug.LogError("[Co-op] " + error);
            enabled = on;
            if (on) CoopMenu.Open = true; // as if someone had come in by the menu
        }

        void Update()
        {
            var s = Coop.Session;
            if (joins && s.Joined)
            {
                var me = s.LocalSeat(LocalDevices.KeyboardKey);
                if (me == null) { if (Time.frameCount % 30 == 0) s.Join(SeatSource.Keyboard, LocalDevices.KeyboardKey); }
                else if (!me.Ready && Time.frameCount % 30 == 0) s.SetReady(me, true);
            }
            if (startAt > 0 && s.IsHost && s.Phase == CoopPhase.Lobby && s.Seats.Count >= startAt && s.StartGame()) startAt = 0;
        }
    }
}
