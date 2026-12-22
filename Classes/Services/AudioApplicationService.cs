using RePlays.Capture;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace RePlays.Services {
    // the applications whose audio can be recorded on a track of its own, for the settings page. Only on Windows, and only with the
    // experimental "audioTrackPlan" (the recorder that gives them their tracks)
    public static class AudioApplicationService {
        public static bool Enabled => ProfileService.IsWindows && ProfileService.HasExperimental("audioTrackPlan");

        public static string Reply(string data) {
            string requestId = null;
            try {
                requestId = JsonSerializer.Deserialize<AudioApplicationsRequest>(data)?.requestId;
            }
            catch (Exception e) when (e is JsonException or ArgumentNullException) { }
            if (!VideoList.IsValidRequestId(requestId)) requestId = null;

            var found = Enabled ? AudioApplicationList.From(OpenWindows(), Path.GetFileName(Environment.ProcessPath)) : [];
            var body = new List<object>();
            foreach (var a in found) body.Add(new { name = a.Name, title = a.Title, windowClassNameId = a.Window });
            var message = new WebMessage { message = "AudioApplications", data = JsonSerializer.Serialize(new { requestId, ok = Enabled, applications = body }) };
            return JsonSerializer.Serialize(message);
        }

        static List<OpenWindow> OpenWindows() {
            var windows = new List<OpenWindow>();
            foreach (var process in Process.GetProcesses()) {
                using (process) {
                    try {
                        nint handle = process.MainWindowHandle;
                        if (handle == 0) continue;
                        // the name of the process is that of its executable, and reading it needs no right over the process
                        windows.Add(new OpenWindow(WindowService.GetWindowTitle(handle), WindowService.GetClassName(handle), process.ProcessName + ".exe"));
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) {
                        // it ended meanwhile
                    }
                }
            }
            return windows;
        }

        sealed class AudioApplicationsRequest {
            public string requestId { get; set; }
        }
    }
}
