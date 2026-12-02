using System;
using System.Text;
using ValheimVRMod.VRCore.UI;

namespace ValheimVRMod.VRCore.Backends
{
    // The keyboard of a backend without a system keyboard: one that VHVR draws on the GUI panel.
    public sealed class VirtualKeyboardBackend : IVRKeyboardBackend
    {
        public bool IsAvailable => true;
        public bool IsInGame => true;
        public void ListenClosed(Action listener) => VirtualKeyboard.OnClosed += listener;
        // Its Done key is reported as a line break instead.
        public void ListenDone(Action listener) { }
        public void ListenInput(Action<VRKeyboardInput> listener)
        {
            VirtualKeyboard.OnKey += key => {
                byte[] bytes = new byte[8];
                Encoding.UTF8.GetBytes(key, 0, key.Length, bytes, 0);
                listener(new VRKeyboardInput {
                    cNewInput0 = bytes[0], cNewInput1 = bytes[1], cNewInput2 = bytes[2], cNewInput3 = bytes[3],
                    cNewInput4 = bytes[4], cNewInput5 = bytes[5], cNewInput6 = bytes[6], cNewInput7 = bytes[7] });
            };
        }
        public string Show(string existingText) => VirtualKeyboard.Show(existingText) ? null : "NoGuiCanvas";
        public void Hide() => VirtualKeyboard.Hide();
        // Every key carries what it types, so there is never anything to read back.
        public void ReadText(StringBuilder text, uint capacity) { }
    }
}
