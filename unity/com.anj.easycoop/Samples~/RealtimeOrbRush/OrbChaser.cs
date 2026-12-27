using EasyCoop;
using UnityEngine;

namespace OrbRushSample
{
    /// <summary>An enemy. In its CoopEntity's ownerOnly list, so it only runs on the host.</summary>
    public sealed class OrbChaser : MonoBehaviour
    {
        public float speed = 3f, damage = 25f;
        float rest;

        void Update()
        {
            rest -= Time.deltaTime;
            var target = Coop.NearestPlayer(transform.position);
            if (target == null || rest > 0f || !Coop.Running) return;
            var way = target.transform.position - transform.position;
            way.y = 0f;
            transform.position += way.normalized * (speed * Time.deltaTime);
            if (way.sqrMagnitude > 1f) return;
            target.GetComponent<CoopHealth>().Hurt(damage);
            rest = 1f;
        }
    }
}
