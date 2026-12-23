using System;
using System.Runtime.InteropServices;

namespace LibObs {
    using obs_output_t = IntPtr;
    using obs_scene_t = IntPtr;
    using obs_sceneitem_t = IntPtr;
    using obs_source_t = IntPtr;
    using size_t = UIntPtr;

    // Bindings added for the capture stage: scene items (switching the source inside an open output),
    // the frame counters of an output (frames dropped, for the capability probe and the benchmark),
    // the registered output types, and the raw video callback (the screenshot).
    //
    // The signatures follow the headers of libobs (obs.h, obs-scene.h, media-io/video-io.h). None of
    // them was run against a libobs 32.0.2 build by the authors: the code that calls them is behind
    // the experimental flags of captureSettings and is not offered in the interface
    public partial class Obs {
        [StructLayout(LayoutKind.Sequential)]
        public struct vec2 {
            public float x;
            public float y;
        }

        // enum obs_bounds_type
        public const int OBS_BOUNDS_NONE = 0;
        public const int OBS_BOUNDS_STRETCH = 1;
        public const int OBS_BOUNDS_SCALE_INNER = 2;
        // OBS_ALIGN_CENTER
        public const uint OBS_ALIGN_CENTER = 0;

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern obs_source_t obs_scene_get_source(obs_scene_t scene);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_scene_release(obs_scene_t scene);

        [DllImport(importLibrary, CallingConvention = importCall)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool obs_sceneitem_visible(obs_sceneitem_t item);

        [DllImport(importLibrary, CallingConvention = importCall)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool obs_sceneitem_set_visible(obs_sceneitem_t item, [MarshalAs(UnmanagedType.I1)] bool visible);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_sceneitem_remove(obs_sceneitem_t item);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_sceneitem_set_bounds_type(obs_sceneitem_t item, int type);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_sceneitem_set_bounds(obs_sceneitem_t item, ref vec2 bounds);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_sceneitem_set_bounds_alignment(obs_sceneitem_t item, uint alignment);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_sceneitem_set_pos(obs_sceneitem_t item, ref vec2 pos);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern uint obs_source_get_width(obs_source_t source);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern uint obs_source_get_height(obs_source_t source);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern int obs_output_get_frames_dropped(obs_output_t output);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern int obs_output_get_total_frames(obs_output_t output);

        [DllImport(importLibrary, CallingConvention = importCall)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool obs_enum_output_types(size_t idx, [MarshalAs(UnmanagedType.CustomMarshaler, MarshalTypeRef = typeof(UTF8StringMarshaler))] ref string id);

        // struct video_scale_info
        [StructLayout(LayoutKind.Sequential)]
        public struct video_scale_info {
            public video_format format;
            public uint width;
            public uint height;
            public video_range_type range;
            public video_colorspace colorspace;
        }

        // void (*)(void *param, struct video_data *frame). The frame is read with Marshal: data[0] is the
        // first pointer of the struct and linesize[0] follows the eight plane pointers
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void raw_video_callback_t(IntPtr param, IntPtr frame);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_add_raw_video_callback(ref video_scale_info conversion, raw_video_callback_t callback, IntPtr param);

        [DllImport(importLibrary, CallingConvention = importCall)]
        public static extern void obs_remove_raw_video_callback(raw_video_callback_t callback, IntPtr param);
    }
}