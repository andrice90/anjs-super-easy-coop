// Only the parts of com.unity.inputsystem the kit uses, by their real names and types, so the code can be compiled without it.
using System;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.Utilities;

namespace UnityEngine.InputSystem.Utilities
{
    public struct ReadOnlyArray<T> : System.Collections.Generic.IReadOnlyList<T>
    {
        public int Count => 0;
        public T this[int i] => default;
        public System.Collections.Generic.IEnumerator<T> GetEnumerator() => throw new NotImplementedException();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => throw new NotImplementedException();
    }
}

namespace UnityEngine.InputSystem.Controls
{
    public class InputControl<T> { public T ReadValue() => default; }
    public class ButtonControl : InputControl<float> { public bool isPressed => false; public bool wasPressedThisFrame => false; }
    public class KeyControl : ButtonControl { }
    public class StickControl : InputControl<Vector2> { }
    public class DpadControl : InputControl<Vector2> { public ButtonControl up, down, left, right; }
}

namespace UnityEngine.InputSystem
{
    public enum InputDeviceChange { Added, Removed, Disconnected, Reconnected, Enabled, Disabled, UsageChanged, ConfigurationChanged }
    public class InputDevice { public int deviceId => 0; }
    public static class InputSystem { public static event Action<InputDevice, InputDeviceChange> onDeviceChange { add { } remove { } } }

    public enum Key { Digit1 = 41 }

    public class Pointer : InputDevice
    {
        public static Pointer current => null;
        public InputControl<Vector2> delta, position;
        public ButtonControl press;
    }

    public class Keyboard : InputDevice
    {
        public event Action<char> onTextInput { add { } remove { } }
        public KeyControl this[Key k] => null;
        public static Keyboard current => null;
        public KeyControl wKey, aKey, sKey, dKey, eKey, fKey, qKey, spaceKey, leftShiftKey, leftCtrlKey, rightShiftKey, rightCtrlKey, enterKey, numpadEnterKey, tabKey, escapeKey, backspaceKey;
        public KeyControl leftArrowKey, rightArrowKey, upArrowKey, downArrowKey, slashKey, periodKey;
    }

    public class Mouse : Pointer
    {
        public new static Mouse current => null;
        public ButtonControl leftButton, rightButton;
    }

    public class Gamepad : InputDevice
    {
        public static ReadOnlyArray<Gamepad> all => default;
        public static Gamepad current => null;
        public StickControl leftStick, rightStick;
        public DpadControl dpad;
        public ButtonControl buttonSouth, buttonEast, buttonWest, buttonNorth, leftShoulder, rightShoulder, leftTrigger, rightTrigger, startButton, selectButton;
        public void SetMotorSpeeds(float low, float high) { }
    }
}
