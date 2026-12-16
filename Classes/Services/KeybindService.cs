using RePlays.Utils;
using SharpHook;
using SharpHook.Data;
using SharpHook.Providers;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Services {
    public static class KeybindService {
        private static readonly HashSet<string> pressedKeys = [];
        private static readonly HashSet<string> cachePressedKeys = [];
        static SimpleGlobalHook globalHook;

        public static string EditId { get; internal set; }

        // false when the hook could not start (a Wayland session, or no permission to read the input):
        // the settings page says so instead of showing shortcuts that never fire
        public static bool HookRunning { get; private set; }
        public static string HookError { get; private set; }

        public static void Start() {
            Logger.WriteLine("Starting KeybindService...");

            //Create keybinds
            HotkeyRegistry.Reload();

            //Create hook
            try {
                UioHookProvider.Instance.KeyTypedEnabled = false;
                globalHook = new SimpleGlobalHook(UioHookProvider.Instance);
                globalHook.KeyPressed += OnKeyPressed;
                globalHook.KeyReleased += OnKeyReleased;
                globalHook.MousePressed += OnMousePressed;
                globalHook.MouseReleased += OnMouseReleased;
                globalHook.RunAsync(GlobalHookType.All, true).ContinueWith(t => {
                    if (t.IsFaulted) {
                        HookRunning = false;
                        HookError = t.Exception?.GetBaseException().Message;
                        Logger.WriteLine("The global keyboard hook stopped: " + HookError);
                    }
                });
                HookRunning = true;
            }
            catch (System.Exception e) {
                HookRunning = false;
                HookError = e.Message;
                Logger.WriteLine("The global keyboard hook could not start, shortcuts are unavailable: " + e.Message);
            }
        }

        private static void OnKeyPressed(object? sender, KeyboardHookEventArgs e) {
            OnInputPressed(GetKeyName(e.Data.KeyCode));
        }

        private static void OnKeyReleased(object? sender, KeyboardHookEventArgs e) {
            OnInputReleased(GetKeyName(e.Data.KeyCode));
        }

        private static void OnMousePressed(object? sender, MouseHookEventArgs e) {
            string name = GetMouseButtonName(e.Data.Button);
            if (name != null) OnInputPressed(name);
        }

        private static void OnMouseReleased(object? sender, MouseHookEventArgs e) {
            string name = GetMouseButtonName(e.Data.Button);
            if (name != null) OnInputReleased(name);
        }

        private static string GetKeyName(KeyCode keyCode) {
            // Strip the "Vc" prefix; this is the format stored in user settings.
            return keyCode.ToString()[2..];
        }

        private static string GetMouseButtonName(MouseButton button) {
            return button switch {
                MouseButton.Button2 => "MouseRight",
                MouseButton.Button3 => "MouseMiddle",
                MouseButton.Button4 => "Mouse4",
                MouseButton.Button5 => "Mouse5",
                _ => null,
            };
        }

        private static void OnInputPressed(string keyCode) {
            bool isNew = pressedKeys.Add(keyCode);
            if (EditId == null) {
                // the most specific chord that this press completes fires, and only that one (F9 does not
                // also fire when Ctrl+F9 is pressed). A key that is held and repeats does not fire again
                if (isNew) {
                    foreach (var binding in HotkeyRegistry.Matching(pressedKeys, keyCode)) {
                        var action = HotkeyRegistry.ActionFor(binding.Id);
                        if (action == null) continue;
                        Logger.WriteLine($"Key: [{string.Join(",", binding.Keys)}], Action: [{binding.Id}]");
                        try {
                            action.Action();
                        }
                        catch (System.Exception e) {
                            Logger.WriteLine($"The action {binding.Id} failed: {e}");
                        }
                    }
                }
            }
            else {
                if (!pressedKeys.SetEquals(cachePressedKeys)) {
                    Logger.WriteLine($"KeysDown: [{string.Join(",", pressedKeys)}]");
                }
            }
            cachePressedKeys.Add(keyCode);
        }

        private static void OnInputReleased(string keyCode) {
            if (EditId != null) {
                string editing = EditId;
                EditId = null;
                Logger.WriteLine($"Exiting keybind edit mode.");
                if (HotkeyRegistry.ApplyEdit(editing, pressedKeys.ToArray())) {
                    WebMessage.SendMessage(Functions.GetUserSettings());
                }
                else {
                    // refused: the interface shows what is saved again
                    WebMessage.SendMessage(Functions.GetUserSettings());
                }
            }
            pressedKeys.Remove(keyCode);
            cachePressedKeys.Remove(keyCode);
        }

        public static void Stop() {
            Logger.WriteLine("Stopping KeybindService...");

            if (globalHook == null) return;
            globalHook.KeyPressed -= OnKeyPressed;
            globalHook.KeyReleased -= OnKeyReleased;
            globalHook.MousePressed -= OnMousePressed;
            globalHook.MouseReleased -= OnMouseReleased;
            globalHook.Dispose();
        }
    }
}