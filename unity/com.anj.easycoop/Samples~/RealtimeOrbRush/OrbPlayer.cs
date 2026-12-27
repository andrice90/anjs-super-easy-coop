using EasyCoop;
using UnityEngine;

namespace OrbRushSample
{
    /// <summary>A player's controller. It reads its own seat, so it's the same for a keyboard, a pad, a phone and another PC.</summary>
    public sealed class OrbPlayer : MonoBehaviour
    {
        public float speed = 7f, dashSpeed = 20f, dashSeconds = 0.15f;
        CoopEntity me;
        CoopHealth health;
        float dashing;

        void Awake()
        {
            me = GetComponent<CoopEntity>();
            health = GetComponent<CoopHealth>();
            me.Heard += (what, value) => { if (what == "dash") transform.localScale = new Vector3(0.7f, 1.2f, 0.7f); }; // on every PC
        }

        void Update()
        {
            transform.localScale = Vector3.MoveTowards(transform.localScale, Vector3.one, Time.deltaTime * 3f);
            if (!me.IsMine || !health.IsUp) return;
            var input = me.Input;
            dashing -= Time.deltaTime;
            if (input.WasPressed(CoopButton.A) && dashing < -0.5f) { dashing = dashSeconds; me.Shout("dash"); }
            transform.position += new Vector3(input.MoveX, 0f, input.MoveY) * ((dashing > 0f ? dashSpeed : speed) * Time.deltaTime);
        }
    }
}
