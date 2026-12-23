using System;
using System.Runtime.InteropServices;
using static LibObs.Obs;

namespace RePlays.Recorders {
    // the path of the last file the replay buffer wrote. libobs answers by filling the structure it is given, and
    // libobs-sharp declares it passed by value: the answer went to a copy and no save was ever confirmed
    static class LastReplayPath {
        [DllImport("obs", CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool proc_handler_call(IntPtr handler, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref calldata_t data);

        // the text belongs to the structure: read, never freed on its own
        [DllImport("obs", CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool calldata_get_string(ref calldata_t data, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out IntPtr text);

        [DllImport("obs", CallingConvention = CallingConvention.Cdecl)]
        static extern void bfree(IntPtr memory);

        // null while a save is being written, and before the first one
        public static string Read(IntPtr procHandler) {
            calldata_t data = new();
            try {
                if (!proc_handler_call(procHandler, "get_last_replay", ref data)) return null;
                return calldata_get_string(ref data, "path", out IntPtr text) ? Marshal.PtrToStringUTF8(text) : null;
            }
            finally {
                if (data.stack != IntPtr.Zero) bfree(data.stack);
            }
        }
    }
}
