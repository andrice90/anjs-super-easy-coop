namespace SlapSoccer.Net
{
    public interface ICharacterInputRelay
    {
        SlapInput ReadRelayedInput();
    }

    /// <summary>CharacterInputSource adapter so SlapCharacter stays netcode-agnostic.</summary>
    public class RelayInputSource : CharacterInputSource
    {
        ICharacterInputRelay relay;

        void Awake() => relay = GetComponent<ICharacterInputRelay>();

        public override SlapInput ReadInput(SlapCharacter c) => relay != null ? relay.ReadRelayedInput() : default;
    }
}
