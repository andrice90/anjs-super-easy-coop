using System;
using Unity.Netcode;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Single-shot safe NGO shutdown so application quit / play-mode exit
    /// does not double-dispose NetworkSceneManager (known NRE in NGO Dispose).
    /// </summary>
    public static class NetworkShutdown
    {
        static bool s_completedThisProcess;

        /// <summary>Reset when starting a new listen session so later shutdowns work.</summary>
        public static void ResetForNewSession()
        {
            s_completedThisProcess = false;
        }

        public static void TryShutdown()
        {
            if (s_completedThisProcess)
                return;

            var nm = NetworkManager.Singleton;
            if (nm == null)
            {
                s_completedThisProcess = true;
                return;
            }

            try
            {
                // IsListening covers host/server/client once started.
                if (nm.IsListening || nm.IsServer || nm.IsClient)
                {
                    nm.Shutdown();
                    Debug.Log("[NetworkShutdown] NetworkManager.Shutdown complete.");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[NetworkShutdown] Shutdown threw (ignored): {e.Message}");
            }
            finally
            {
                s_completedThisProcess = true;
            }
        }
    }
}
