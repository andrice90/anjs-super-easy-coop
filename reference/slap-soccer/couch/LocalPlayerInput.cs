using UnityEngine;
using UnityEngine.InputSystem;

namespace SlapSoccer
{
    /// <summary>
    /// Mouse-only control: the cursor, projected onto the slap plane, is the hand target, and the body
    /// walks toward its hand (faster the further the arm is stretched; see SlapCharacter.HandMoveStep).
    /// F or left-click kicks; with a weapon in hand (FULL-AUTO gun, BAZOOKA launcher) left-click fires instead.
    /// </summary>
    public class LocalPlayerInput : CharacterInputSource
    {
        public Camera Cam;

        Vector3 handTarget;
        bool hasTarget;
        bool fire;
        bool kick;

        void Update()
        {
            // Sample in Update (frame rate), consumed in FixedUpdate by the character.
            var kb = Keyboard.current;
            // Menus (Esc, settings, how-to-play) don't pause an online match, but your player stands still.
            // So does a pointer on the tuning panel: dragging a slider mustn't walk you or kick.
            if (Net.SlapNetworkSession.HideWorldUI || SlapTuningPanel.PointerOver) { hasTarget = fire = kick = false; return; }
            kick = kb != null && kb.fKey.isPressed;

            var cam = Cam != null ? Cam : IsoCameraFollow.CameraFor(gameObject);
            var mouse = Mouse.current;
            hasTarget = false;
            bool click = mouse != null && mouse.leftButton.isPressed;
            fire = click;
            var character = GetComponent<SlapCharacter>();
            if (click && (character == null || !character.HoldingWeapon)) kick = true;
            if (cam == null || mouse == null) return;

            float planeY = character != null && character.Arm != null ? character.Arm.SlapPlaneY : transform.position.y + 0.5f;
            Ray ray = cam.ScreenPointToRay(mouse.position.ReadValue());
            var plane = new Plane(Vector3.up, new Vector3(0f, planeY, 0f));
            if (plane.Raycast(ray, out float dist))
            {
                handTarget = ray.GetPoint(dist);
                hasTarget = true;
            }
        }

        public override SlapInput ReadInput(SlapCharacter character) =>
            new SlapInput { HandTarget = handTarget, HasHandTarget = hasTarget, Fire = fire, Kick = kick };
    }
}
