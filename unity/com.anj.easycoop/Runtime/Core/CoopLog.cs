using System;

namespace EasyCoop
{
    /// <summary>Where the core's messages go. The engine layer points these at its own log. Called from socket threads too.</summary>
    public static class CoopLog
    {
        public static Action<string> Info = _ => { };
        public static Action<string> Warn = _ => { };
        public static Action<string> Error = _ => { };
    }
}
