using System;
using System.Collections.Generic;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>
    /// What a game needs of co-op, in one place. It's running as soon as there's an Assets/Resources/EasyCoop/config.json, with
    /// nothing to put in a scene. Solo is a party of one through the same calls, so there's one code path to keep working.
    /// </summary>
    public static class Coop
    {
        public static CoopManager Manager { get; internal set; }
        /// <summary>False in a project with no config: the game runs as it did before co-op.</summary>
        public static bool Available => Manager != null;
        public static CoopSession Session => Manager.Session;
        public static CoopConfig Config => Manager.Session.Config;
        /// <summary>This PC decides: enemies, damage, loot, doors, waves. True for solo and couch.</summary>
        public static bool IsHost => Manager == null || Manager.Session.IsHost;
        public static bool Playing => Manager != null && Manager.Session.Phase == CoopPhase.Playing;
        /// <summary>A game is on and nobody has paused it.</summary>
        public static bool Running => Playing && !Manager.Session.Paused;

        /// <summary>The players in the game, on every PC, in the order they sat down.</summary>
        public static IEnumerable<Seat> Players
        {
            get
            {
                if (Manager == null) yield break;
                foreach (var s in Manager.Session.Seats.All) if (s.Playing) yield return s;
            }
        }

        public static int PlayerCount
        {
            get { int n = 0; foreach (var _ in Players) n++; return Math.Max(1, n); }
        }

        /// <summary>Multiply a number by the config's scaling for the players there are now: enemy health, wave sizes.</summary>
        public static float Scale(string what) => Manager == null ? 1f : (float)Config.Scale(what, PlayerCount);

        // Raised by the manager, on every PC, once the game's scene is loaded there.
        /// <summary>The game is on and its scene is up. On the host every PC's is, so it's safe to begin.</summary>
        public static event Action GameReady;
        /// <summary>A player's in: at the start or dropping in later.</summary>
        public static event Action<Seat> PlayerEntered;
        public static event Action<Seat> PlayerLeft;
        public static event Action<string> GameEnded;
        public static event Action LobbyOpened;
        /// <summary>Nobody's left standing (host). With nobody listening the game simply ends.</summary>
        public static event Action PartyWiped;

        internal static void RaiseReady() => GameReady?.Invoke();
        internal static void RaiseEntered(Seat s) => PlayerEntered?.Invoke(s);
        internal static void RaiseLeft(Seat s) => PlayerLeft?.Invoke(s);
        internal static void RaiseEnded(string r) => GameEnded?.Invoke(r);
        internal static void RaiseLobby() => LobbyOpened?.Invoke();
        internal static bool RaiseWiped() { PartyWiped?.Invoke(); return PartyWiped != null; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() // with domain reload turned off, statics live on between plays
        {
            Manager = null;
            GameReady = null; PlayerEntered = PlayerLeft = null; GameEnded = null; LobbyOpened = PartyWiped = null;
            OnlineService = null;
        }

        // ---------- Things in the world ----------

        /// <summary>Host only: make a prefab (one with a CoopEntity) on every PC. Use it in place of Instantiate for anything shared.</summary>
        public static CoopEntity Spawn(string prefab, Vector3 at, Quaternion turned, Seat owner = null) =>
            Manager.View.EntityOf(Session.World.Spawn(prefab, CoopEntity.ToPose(at, turned), owner != null ? owner.Id : 0));

        public static CoopEntity Spawn(CoopEntity prefab, Vector3 at, Quaternion turned, Seat owner = null) => Spawn(prefab.name, at, turned, owner);

        /// <summary>Host only: in place of Destroy for anything shared.</summary>
        public static void Despawn(CoopEntity e)
        {
            if (e != null && e.Thing != null) Session.World.Despawn(e.Thing);
        }

        /// <summary>Host only: take the party to another scene, in place of SceneManager.LoadScene.</summary>
        public static void LoadScene(string scene) => Manager.LoadScene(scene);

        /// <summary>Everything shared there is now. The list doesn't change while you go through it.</summary>
        public static IReadOnlyList<CoopEntity> Entities => Manager.View.All;

        /// <summary>Shake the pad or phone of a player at this PC. Nothing happens for anyone else's.</summary>
        public static void Rumble(Seat seat, float strength = 0.5f, float seconds = 0.15f) => Manager.Devices.Rumble(seat, strength, seconds);

        /// <summary>A player's character on this PC, null if they have none.</summary>
        public static CoopEntity PlayerOf(Seat s) => Manager.View.PlayerOf(s);

        /// <summary>
        /// The nearest player who's up, or null: what an enemy should chase, in place of FindWithTag("Player").
        /// </summary>
        public static CoopEntity NearestPlayer(Vector3 to, float within = float.PositiveInfinity)
        {
            CoopEntity best = null;
            float least = within * within;
            foreach (var s in Players)
            {
                var e = PlayerOf(s);
                if (e == null || (Manager.Party != null && IsHost && Manager.Party.LifeOf(s.Id) != PartyLife.Up && Manager.Party.MaxOf(s.Id) > 0)) continue;
                float d = (e.transform.position - to).sqrMagnitude;
                if (d < least) { least = d; best = e; }
            }
            return best;
        }

        // ---------- Starting, for a menu of your own (CoopMenu.Enabled = false) ----------

        /// <summary>One player with every device at this PC (both sides of the keyboard, any pad), straight into the game.</summary>
        public static bool PlaySolo()
        {
            if (!IsHost || Session.IsOnline || Session.Phase != CoopPhase.Lobby) return false;
            foreach (var other in new List<Seat>(Session.Seats.All)) if (other.DeviceKey != LocalDevices.KeyboardKey) Session.Leave(other);
            Manager.Devices.OnePlayer = true;
            var s = Session.Join(SeatSource.Keyboard, LocalDevices.KeyboardKey);
            Session.SetReady(s, true);
            return Session.StartGame();
        }

        public static bool OpenPhones() => Manager.OpenPhones();
        public static bool HostLan(out string error) => Manager.HostLan(out error);
        public static bool JoinLan(string address, out string error) => Manager.JoinLan(address, out error);
        /// <summary>Steam, when the project has com.anj.easycoop.steam. Null otherwise.</summary>
        public static ICoopOnlineService OnlineService { get; set; }

        /// <summary>The host closes the game to other PCs; a client leaves it.</summary>
        public static void LeaveOnline() => Manager.LeaveOnline();
    }

    /// <summary>A service that finds friends over the internet: Steam here, and room for others.</summary>
    public interface ICoopOnlineService
    {
        string Name { get; }
        bool Ready { get; }
        /// <summary>One line for the menu: what it's doing or why it can't.</summary>
        string Status { get; }
        string PlayerName { get; }
        bool InLobby { get; }
        void Tick();
        void Host();
        void Join(ulong lobby);
        void Leave();
        /// <summary>The service has an invite window of its own. Steam's is there only when Steam started the game.</summary>
        bool HasInviteWindow { get; }
        void OpenInvite();
        List<CoopFriend> Friends();
        void Invite(ulong friend);
        List<CoopFriendGame> Games();
    }

    public struct CoopFriend { public ulong Id; public string Name; public bool InGame; }
    public struct CoopFriendGame { public ulong Lobby; public string Name; public int Players, MaxPlayers; public bool Playing; }
}
