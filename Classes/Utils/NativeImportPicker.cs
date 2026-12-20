using System.Collections.Generic;
using System.Linq;

namespace RePlays.Utils {
    // the dialog that chooses the files to import. Windows only: Linux has no dialog here (spike S5, zenity/kdialog, is not
    // done) and the interface offers a typed path there. It must be called on the thread of the interface
    public static class NativeImportPicker {
#if WINDOWS
        public const bool Available = true;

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

        public static List<string> Pick() => new List<string>();
#endif
    }
}
