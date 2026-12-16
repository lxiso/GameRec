using RePlays.Services;

namespace RePlays.Classes.Services.Keybinds {
    public class ScreenshotKeybind : Keybind {
        public ScreenshotKeybind() {
            Id = "TakeScreenshot";
            DefaultKeys = [];
            SetKeybind();
        }

        public override void Action() {
            ScreenshotService.Request();
        }
    }

    public class SwitchGameKeybind : Keybind {
        public SwitchGameKeybind() {
            Id = "SwitchGame";
            DefaultKeys = [];
            SetKeybind();
        }

        public override void Action() {
            SourceSwitchService.CycleSource();
        }
    }
}