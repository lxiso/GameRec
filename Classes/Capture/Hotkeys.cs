using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Capture {
    // a chord is a list of key names as the hook reports them (the "Vc" prefix stripped:
    // LeftControl, F9, Mouse4...). These names are what is saved in userSettings.json, so the
    // saved text is never rewritten; Left/Right variants are only treated as equal when the chords
    // are compared for conflicts
    public static class Chord {
        public static string Normalize(string key) {
            if (string.IsNullOrEmpty(key)) return "";
            return key switch {
                "LeftControl" or "RightControl" => "Control",
                "LeftShift" or "RightShift" => "Shift",
                "LeftAlt" or "RightAlt" => "Alt",
                "LeftMeta" or "RightMeta" => "Meta",
                _ => key,
            };
        }

        public static bool IsModifier(string key) => Normalize(key) is "Control" or "Shift" or "Alt" or "Meta";

        // sorted, distinct and without Left/Right, so two spellings of one chord compare equal
        public static string[] NormalizeAll(IEnumerable<string> keys) {
            return (keys ?? []).Select(Normalize).Where(k => k.Length > 0).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToArray();
        }

        public static string Format(IEnumerable<string> keys) => string.Join("+", NormalizeAll(keys));
    }

    // Scope is "global" or the title of the game whose profile overrides the shortcut
    public sealed record HotkeyBinding(string Id, string[] Keys, bool Disabled = false, string Scope = "global") {
        public bool IsActive => !Disabled && Keys != null && Keys.Length > 0;
    }

    public static class HotkeyMatcher {
        // the bindings that fire when newKey has just been pressed while pressed is held. The most
        // specific chord wins: with F9 and Ctrl+F9 bound, Ctrl+F9 fires only Ctrl+F9. A chord only
        // counts when the key that was just pressed is part of it, so pressing F10 while F9 is
        // still held does not fire F9 again. Equally specific chords all fire (two actions on one
        // chord are refused when saving, so this only happens with a hand edited file)
        public static IReadOnlyList<HotkeyBinding> Select(IEnumerable<HotkeyBinding> bindings, ISet<string> pressed, string newKey) {
            var candidates = new List<HotkeyBinding>();
            foreach (var b in bindings) {
                if (!b.IsActive) continue;
                if (!b.Keys.Contains(newKey)) continue;
                if (!b.Keys.All(pressed.Contains)) continue;
                candidates.Add(b);
            }
            if (candidates.Count == 0) return candidates;
            int best = candidates.Max(c => c.Keys.Length);
            return candidates.Where(c => c.Keys.Length == best).ToList();
        }
    }

    // which shortcuts are live for a game: the fixed actions with the game's own keys over them, and
    // the clip shortcuts of the game when it has a list (which replaces the global list)
    public static class HotkeySets {
        public static readonly IReadOnlyDictionary<string, string[]> FixedDefaults = new Dictionary<string, string[]> {
            ["StartStopRecording"] = ["LeftControl", "F9"],
            ["CreateBookmark"] = ["F8"],
            // new actions start without a key: a default that another action already uses would be a surprise
            ["TakeScreenshot"] = [],
            ["SwitchGame"] = [],
        };

        public static List<HotkeyBinding> Build(
            IReadOnlyDictionary<string, (string[] Keys, bool Disabled)> fixedSaved,
            IEnumerable<string> fixedIds,
            IReadOnlyList<ClipHotkey> globalClips,
            ProfileOverrides overrides,
            string scope = "global") {
            var result = new List<HotkeyBinding>();
            foreach (string id in fixedIds) {
                string[] keys = FixedDefaults.TryGetValue(id, out var d) ? d : [];
                bool disabled = false;
                if (fixedSaved != null && fixedSaved.TryGetValue(id, out var saved)) {
                    keys = saved.Keys ?? [];
                    disabled = saved.Disabled;
                }
                if (overrides?.keybinds != null && overrides.keybinds.TryGetValue(id, out var o)) {
                    keys = o.keys ?? [];
                    disabled = o.disabled;
                }
                result.Add(new HotkeyBinding(id, keys, disabled, scope));
            }
            foreach (var c in overrides?.clipHotkeys ?? globalClips ?? []) {
                result.Add(new HotkeyBinding(c.id, c.keys ?? [], c.disabled, scope));
            }
            return result;
        }
    }

    public enum ConflictKind {
        // C1, two actions on the same chord
        Duplicate,
        // C2, one chord is part of another (F9 and Ctrl+F9): the longer one wins when pressed
        Shadow,
        // C4, a chord the OS or a known overlay already uses
        Reserved,
        // C6, the hook does not swallow keys, so the game receives the chord too
        GameReceivesKey,
    }

    public enum ConflictSeverity { Info, Warning, Block }

    public sealed record HotkeyConflict(ConflictKind Kind, ConflictSeverity Severity, string ActionId, string OtherActionId, string Chord, string Note);

    public static class ReservedChords {
        // the intocable ones are refused; the rest only warn. The list of third party overlay
        // defaults is from their documentation and is not verified against the installed versions
        public static readonly IReadOnlyList<(string Chord, bool Block, string Owner)> All = [
            ("Alt+F4", true, "Windows (close window)"),
            ("Alt+Control+Delete", true, "Windows (secure attention)"),
            ("Control+Shift+Escape", false, "Windows (Task Manager)"),
            ("Meta+L", false, "Windows (lock)"),
            ("Meta+G", false, "Xbox Game Bar"),
            ("Alt+Meta+R", false, "Xbox Game Bar (record)"),
            ("Alt+Meta+PrintScreen", false, "Xbox Game Bar (screenshot)"),
            ("PrintScreen", false, "Windows (screenshot)"),
            ("Alt+F9", false, "NVIDIA overlay (record, default)"),
            ("Alt+F10", false, "NVIDIA overlay (instant replay save, default)"),
            ("Alt+Z", false, "NVIDIA overlay"),
            ("Control+Shift+R", false, "AMD overlay (record, default)"),
        ];

        public static (bool Block, string Owner)? Find(string[] keys) {
            string chord = Chord.Format(keys);
            foreach (var r in All) {
                if (Chord.Format(r.Chord.Split('+')) == chord) return (r.Block, r.Owner);
            }
            return null;
        }
    }

    public static class HotkeyConflictChecker {
        // the conflicts inside one set of shortcuts that are all live at once
        public static IReadOnlyList<HotkeyConflict> Check(IEnumerable<HotkeyBinding> bindings) {
            var active = bindings.Where(b => b.IsActive).ToList();
            var result = new List<HotkeyConflict>();

            for (int i = 0; i < active.Count; i++) {
                var a = active[i];
                string chordA = Chord.Format(a.Keys);
                var reserved = ReservedChords.Find(a.Keys);
                if (reserved != null) {
                    result.Add(new HotkeyConflict(ConflictKind.Reserved, reserved.Value.Block ? ConflictSeverity.Block : ConflictSeverity.Warning,
                        a.Id, null, chordA, reserved.Value.Owner));
                }
                // the key reaches the foreground game as well. Informative, once per action, and
                // only for the chords without a modifier (a game rarely reads Ctrl+F10)
                if (a.Keys.Length == 1 && !Chord.IsModifier(a.Keys[0])) {
                    result.Add(new HotkeyConflict(ConflictKind.GameReceivesKey, ConflictSeverity.Info, a.Id, null, chordA, "the game also receives this key"));
                }

                for (int j = i + 1; j < active.Count; j++) {
                    var b = active[j];
                    var na = Chord.NormalizeAll(a.Keys);
                    var nb = Chord.NormalizeAll(b.Keys);
                    string chordB = Chord.Format(b.Keys);
                    if (na.SequenceEqual(nb)) {
                        result.Add(new HotkeyConflict(ConflictKind.Duplicate, ConflictSeverity.Block, a.Id, b.Id, chordA, "same chord"));
                    }
                    else if (nb.All(na.Contains)) {
                        // b is part of a: a is the more specific one and wins
                        result.Add(new HotkeyConflict(ConflictKind.Shadow, ConflictSeverity.Warning, a.Id, b.Id, chordA, $"{chordA} wins over {chordB}"));
                    }
                    else if (na.All(nb.Contains)) {
                        result.Add(new HotkeyConflict(ConflictKind.Shadow, ConflictSeverity.Warning, b.Id, a.Id, chordB, $"{chordB} wins over {chordA}"));
                    }
                }
            }
            return result;
        }

        public static bool HasBlocking(IEnumerable<HotkeyConflict> conflicts) => conflicts.Any(c => c.Severity == ConflictSeverity.Block);

        // C3, global against a game's own set. A game's override replaces the global entry with
        // the same id (a clip shortcut or an action id) and the rest stays, so what has to be
        // free of conflicts is the set that is live while that game is on, one per game
        public static IReadOnlyDictionary<string, IReadOnlyList<HotkeyConflict>> CheckEffectiveSets(
            IReadOnlyList<HotkeyBinding> global, IReadOnlyDictionary<string, IReadOnlyList<HotkeyBinding>> perGameOverrides) {
            var result = new Dictionary<string, IReadOnlyList<HotkeyConflict>> { ["global"] = Check(global) };
            foreach (var (game, overrides) in perGameOverrides ?? new Dictionary<string, IReadOnlyList<HotkeyBinding>>()) {
                result[game] = Check(Effective(global, overrides));
            }
            return result;
        }

        public static IReadOnlyList<HotkeyBinding> Effective(IReadOnlyList<HotkeyBinding> global, IReadOnlyList<HotkeyBinding> overrides) {
            var byId = global.ToDictionary(b => b.Id, b => b);
            foreach (var o in overrides ?? []) byId[o.Id] = o;
            return byId.Values.ToList();
        }

        // a new action takes its default chord only when nothing already uses it (the same
        // chord, or one that contains it or is contained in it); otherwise it starts without a key
        public static string[] DefaultOrUnassigned(string[] candidate, IEnumerable<HotkeyBinding> existing) {
            if (candidate == null || candidate.Length == 0) return [];
            var probe = new HotkeyBinding("__candidate__", candidate);
            var conflicts = Check(existing.Append(probe)).Where(c => c.ActionId == probe.Id || c.OtherActionId == probe.Id);
            return conflicts.Any(c => c.Kind is ConflictKind.Duplicate or ConflictKind.Shadow or ConflictKind.Reserved) ? [] : candidate;
        }
    }
}