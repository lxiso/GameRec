using RePlays.Services;

namespace RePlays.Classes.Services.Keybinds {
    // a clip shortcut: one per entry of the clip list, so they come and go with the settings. The keys
    // are those of the list, not keybindSettings, which is why this never calls SetKeybind
    public class ClipKeybind : Keybind {
        private readonly int seconds;

        public ClipKeybind(string id, int seconds, string[] keys) {
            Id = id;
            this.seconds = seconds;
            Keys = keys;
            DefaultKeys = [];
        }

        public override void Action() {
            // only registers the press and returns: the hook thread is not held while a file is written
            ClipRequestService.Press(Id, seconds);
        }
    }
}