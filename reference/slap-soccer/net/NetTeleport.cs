using Unity.Netcode.Components;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>Resets (kick-off, goal reset, goals going home) snap on other peers instead of interpolating across the pitch.</summary>
    public static class NetTeleport
    {
        public static void Snap(GameObject go, Vector3 position, Quaternion rotation)
        {
            if (!NetAuthority.IsNetworked) return;
            // The side that commits this transform (server, or the owner for players) does the teleport.
            if (go.TryGetComponent(out NetworkTransform nt) && nt.IsSpawned && nt.CanCommitToTransform)
                nt.Teleport(position, rotation, go.transform.localScale);
        }
    }
}
