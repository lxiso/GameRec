using RePlays.Capture;
using RePlays.Classes.Services.Keybinds;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using static RePlays.Identity.Texts;

namespace RePlays.Services {
    // the one list of shortcuts: the fixed actions and the clip shortcuts, global and with the profile of
    // the game that is on. It is replaced as a whole (an array that the hook thread reads without a
    // lock), so a shortcut edited or a game that changes never shows the hook a half built list
    public static class HotkeyRegistry {
        private sealed class Snapshot {
            public HotkeyBinding[] Bindings = [];
            public Dictionary<string, Keybind> Actions = new();
        }

        private static volatile Snapshot current = new();
        private static readonly Dictionary<string, Keybind> fixedActions = new();
        private static readonly object sync = new();
        private static bool reloading;

        public static IReadOnlyList<HotkeyBinding> Bindings => current.Bindings;

        // the fixed actions that exist in this build and with these settings. The ones that depend on a
        // feature that is not verified stay out of the registry (and out of the interface) until it is on
        public static IReadOnlyList<string> ActiveFixedIds() {
            var ids = new List<string> { "StartStopRecording", "CreateBookmark" };
            if (ProfileService.HasExperimental("screenshot")) ids.Add("TakeScreenshot");
            if (ProfileService.HasExperimental("sceneSwitch")) ids.Add("SwitchGame");
            return ids;
        }

        private static Keybind FixedAction(string id) {
            if (fixedActions.TryGetValue(id, out var existing)) return existing;
            Keybind created = id switch {
                "StartStopRecording" => new RecordingKeybind(),
                "CreateBookmark" => new BookmarkKeybind(),
                "TakeScreenshot" => new ScreenshotKeybind(),
                "SwitchGame" => new SwitchGameKeybind(),
                _ => null,
            };
            if (created != null) fixedActions[id] = created;
            return created;
        }

        public static void Reload() {
            lock (sync) {
                // creating an action can save settings, which asks for a reload: that one is this one
                if (reloading) return;
                reloading = true;
                try {
                    var s = SettingsService.Settings;
                    string game = ProfileService.CurrentGame;
                    var overrides = ProfileService.OverridesFor(game);
                    var ids = ActiveFixedIds();
                    foreach (string id in ids) FixedAction(id);

                    var bindings = HotkeySets.Build(SavedFixed(s), ids, s.clipHotkeys, overrides, game ?? "global");
                    var clips = (overrides?.clipHotkeys ?? s.clipHotkeys).ToDictionary(c => c.id, c => c.seconds);
                    var snapshot = new Snapshot { Bindings = bindings.ToArray() };
                    foreach (var b in bindings) {
                        Keybind action = fixedActions.TryGetValue(b.Id, out var f) && ids.Contains(b.Id)
                            ? f
                            : new ClipKeybind(b.Id, clips.TryGetValue(b.Id, out int secs) ? secs : 0, b.Keys);
                        action.Keys = b.Keys;
                        snapshot.Actions[b.Id] = action;
                    }
                    current = snapshot;
                }
                finally {
                    reloading = false;
                }
            }
        }

        private static Dictionary<string, (string[] Keys, bool Disabled)> SavedFixed(SettingsService.SettingsJson s) =>
            s.keybindSettings.ToDictionary(kv => kv.Key, kv => (kv.Value.keys, kv.Value.disabled));

        public static IReadOnlyList<HotkeyBinding> Matching(ISet<string> pressed, string newKey) => HotkeyMatcher.Select(current.Bindings, pressed, newKey);

        public static Keybind ActionFor(string id) => current.Actions.GetValueOrDefault(id);

        // every conflict of the global set and of the set of each game with a profile: the blocking
        // ones refuse a save, the rest are shown
        public static IReadOnlyList<HotkeyConflict> Conflicts(SettingsService.SettingsJson s) {
            var result = new List<HotkeyConflict>();
            var ids = ActiveFixedIds();
            var saved = SavedFixed(s);
            result.AddRange(HotkeyConflictChecker.Check(HotkeySets.Build(saved, ids, s.clipHotkeys, null)));
            foreach (var (game, profile) in s.gameProfiles) {
                if (profile?.overrides == null || (profile.overrides.keybinds == null && profile.overrides.clipHotkeys == null)) continue;
                var set = HotkeySets.Build(saved, ids, s.clipHotkeys, profile.overrides, game);
                // a game's conflicts are those of its own effective set
                result.AddRange(HotkeyConflictChecker.Check(set).Select(c => c with { Note = game + ": " + c.Note }));
            }
            return result;
        }

        public static IReadOnlyList<HotkeyConflict> Validate(SettingsService.SettingsJson s) {
            return Conflicts(s).Where(c => c.Severity == ConflictSeverity.Block).DistinctBy(c => (c.ActionId, c.OtherActionId, c.Chord)).ToList();
        }

        // the keys pressed while an action was being edited. The id is "<action>" for the global set or
        // "<game>::<action>" for a game's own. Returns false (and changes nothing) when the keys would
        // make two actions share a chord
        public static bool ApplyEdit(string editId, string[] keys) {
            string scope = "global";
            string id = editId;
            int split = editId.IndexOf("::", StringComparison.Ordinal);
            if (split > 0) {
                scope = editId[..split];
                id = editId[(split + 2)..];
            }
            var s = SettingsService.Settings;
            // a conflict that was already there does not make a new edit impossible: only one the edit introduces does
            var already = Validate(s).Select(c => (c.ActionId, c.OtherActionId, c.Chord)).ToHashSet();

            // what it was, to put it back when the new keys are refused
            Action undo;
            if (scope == "global") {
                var clip = s.clipHotkeys.FirstOrDefault(c => c.id == id);
                if (clip != null) {
                    var before = clip.keys;
                    clip.keys = keys;
                    undo = () => clip.keys = before;
                }
                else {
                    bool had = s.keybindSettings.TryGetValue(id, out var old);
                    s.keybindSettings[id] = new CustomKeybind(had && old.disabled, keys);
                    undo = () => {
                        if (had) s.keybindSettings[id] = old;
                        else s.keybindSettings.Remove(id);
                    };
                }
            }
            else {
                if (!s.gameProfiles.TryGetValue(scope, out var profile)) return false;
                profile.overrides ??= new ProfileOverrides();
                var clip = profile.overrides.clipHotkeys?.FirstOrDefault(c => c.id == id);
                if (clip != null) {
                    var before = clip.keys;
                    clip.keys = keys;
                    undo = () => clip.keys = before;
                }
                else {
                    profile.overrides.keybinds ??= new Dictionary<string, KeybindOverride>();
                    bool had = profile.overrides.keybinds.TryGetValue(id, out var old);
                    profile.overrides.keybinds[id] = new KeybindOverride { keys = keys, disabled = had && old.disabled };
                    undo = () => {
                        if (had) profile.overrides.keybinds[id] = old;
                        else profile.overrides.keybinds.Remove(id);
                    };
                }
            }

            var blocking = Validate(s).Where(c => !already.Contains((c.ActionId, c.OtherActionId, c.Chord))).ToList();
            if (blocking.Count > 0) {
                undo();
                string what = string.Join(", ", blocking.Select(c => $"{c.ActionId} / {c.OtherActionId ?? "reserved"} ({c.Chord})"));
                Logger.WriteLine("Shortcut refused: " + what);
                WebMessage.DisplayModal(T("That shortcut is already in use or reserved: {0}", string.Join(", ", blocking.Select(c => c.Chord).Distinct()).Replace('"', '\'')), T("Shortcuts"), "warning");
                return false;
            }
            Logger.WriteLine($"Set new keybind: Action={editId}, Keys={string.Join(",", keys)}");
            SettingsService.SaveSettings();
            return true;
        }
    }
}