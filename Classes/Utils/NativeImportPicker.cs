using System.Collections.Generic;
using System.Linq;

namespace RePlays.Utils {
    // the dialog that chooses the files to import. Windows only: Linux has no dialog here (spike S5, zenity/kdialog, is not
    // done) and the interface offers a typed path there. It must be called on the thread of the interface
    public static class NativeImportPicker {
#if WINDOWS
        public const bool Available = true;
        public const bool FolderAvailable = true;

        // one folder, for the watched folders. Nothing is created: the folder has to exist
        public static string PickFolder() {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog {
                ShowNewFolderButton = false,
                UseDescriptionForTitle = true,
                Description = "Folder to watch for new videos",
            };
            return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : null;
        }

        // one file, for "Locate...": the dialog opens in the folder the video was in when that folder is still there
        public static string PickOne(string initialDirectory) {
            using var dialog = new System.Windows.Forms.OpenFileDialog {
                Multiselect = false,
                CheckFileExists = true,
                Title = "Locate the video",
                Filter = "Video files (*.mp4;*.mkv;*.mov;*.flv)|*.mp4;*.mkv;*.mov;*.flv|All files (*.*)|*.*",
            };
            if (!string.IsNullOrEmpty(initialDirectory) && System.IO.Directory.Exists(initialDirectory)) dialog.InitialDirectory = initialDirectory;
            return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.FileName : null;
        }

        public static List<string> Pick() {
            using var dialog = new System.Windows.Forms.OpenFileDialog {
                Multiselect = true,
                CheckFileExists = true,
                // the same extensions the import accepts
                Filter = "Video files (*.mp4;*.mkv;*.mov;*.flv)|*.mp4;*.mkv;*.mov;*.flv|All files (*.*)|*.*",
            };
            var result = dialog.ShowDialog();
            if (result != System.Windows.Forms.DialogResult.OK || dialog.FileNames == null) return new List<string>();
            return dialog.FileNames.ToList();
        }
#else
        public const bool Available = false;
        public const bool FolderAvailable = false;

        public static string PickFolder() => null;

        public static string PickOne(string initialDirectory) => null;

        public static List<string> Pick() => new List<string>();
#endif
    }
}
