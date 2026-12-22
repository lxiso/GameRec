using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Capture {
    // the string libobs names a window with, "title:class:exe" (encode_dstr in libobs/util/windows/window-helpers.c): a ':' or a
    // '#' inside a part is written as #3A or #22, without which a title with a ':' would be read as other parts
    public static class ObsWindow {
        // window_priority of window-helpers.h: what has to match when the window is looked for. The title of an application
        // changes and its class can be shared (every Chromium application has the same), so the executable is what counts
        public const int PriorityExe = 2;

        public static string Encode(string title, string className, string exe) => $"{Part(title)}:{Part(className)}:{Part(exe)}";

        private static string Part(string text) => (text ?? "").Replace("#", "#22").Replace(":", "#3A");
    }

    // a window that is open now, as the system describes it
    public sealed record OpenWindow(string Title, string ClassName, string Exe);

    // an application the user can pick, in the shape the settings keep (AudioApplication)
    public sealed record AudioApplicationChoice(string Name, string Title, string Window);

    public static class AudioApplicationList {
        public const int Max = 100;
        const int MaxTitle = 120;

        // one entry for each executable, by name. The application itself is left out: it would record its own player
        public static IReadOnlyList<AudioApplicationChoice> From(IEnumerable<OpenWindow> windows, string ownExe) =>
            (windows ?? [])
                .Where(w => w != null && !string.IsNullOrWhiteSpace(w.Title) && !string.IsNullOrWhiteSpace(w.Exe))
                .Where(w => !string.Equals(w.Exe, ownExe, StringComparison.OrdinalIgnoreCase))
                .GroupBy(w => w.Exe, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Select(w => new AudioApplicationChoice(NameOf(w.Exe), Clean(w.Title), ObsWindow.Encode(w.Title, w.ClassName, w.Exe)))
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Take(Max)
                .ToList();

        static string NameOf(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exe.Length > 4 ? exe[..^4] : exe;

        static string Clean(string title) {
            string text = new(title.Where(c => !char.IsControl(c)).ToArray());
            return text.Length <= MaxTitle ? text : text[..MaxTitle];
        }
    }
}
