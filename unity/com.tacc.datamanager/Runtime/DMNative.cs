// P/Invoke bindings for include/dm/dm.h. Keep in step with that header.
using System;
using System.Runtime.InteropServices;

namespace DataManager
{
    internal static class DMNative
    {
#if UNITY_IOS && !UNITY_EDITOR
        private const string Lib = "__Internal";   // static library on iOS (SPEC.md 10)
#else
        private const string Lib = "dmcore";
#endif

        public const int EvNone = 0, EvConnected = 1, EvDisconnected = 2, EvRejected = 3, EvError = 4,
                         EvPlaybackState = 5, EvBatchBegin = 6, EvManifest = 7, EvItem = 8,
                         EvBatchEnd = 9, EvProjectList = 10, EvPutStored = 11;

        public const uint WantCompression = 1, ControlOnly = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct PlaybackState
        {
            public IntPtr project;
            public int playing, loop, follow_live, source_connected;
            public double time, rate, min_time, max_time;
        }

        // Mirrors dm_event (176 bytes on 64-bit targets; checked at startup).
        [StructLayout(LayoutKind.Sequential)]
        public struct Event
        {
            public int type;
            public int code;
            public ulong batch_id;
            public double time;
            public IntPtr key;
            public ulong hash0, hash1;          // uint8_t hash[16]
            public IntPtr meta;
            public uint meta_length;
            public IntPtr data;
            public ulong data_length;
            public uint count;
            public IntPtr keys;
            public IntPtr hashes;
            public PlaybackState state;
            public IntPtr message;
            public IntPtr internal_;
        }

        [DllImport(Lib)] public static extern IntPtr dm_version();
        [DllImport(Lib)] public static extern uint dm_event_size();

        [DllImport(Lib)]
        public static extern IntPtr dm_connect([MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port,
                                               [MarshalAs(UnmanagedType.LPUTF8Str)] string project,
                                               [MarshalAs(UnmanagedType.LPUTF8Str)] string peerName,
                                               [MarshalAs(UnmanagedType.LPUTF8Str)] string token, uint flags);

        [DllImport(Lib)]
        public static extern IntPtr dm_open_store([MarshalAs(UnmanagedType.LPUTF8Str)] string storePath,
                                                  [MarshalAs(UnmanagedType.LPUTF8Str)] string project,
                                                  double rate, byte[] err, UIntPtr errLen);

        [DllImport(Lib)] public static extern int dm_poll(IntPtr c, ref Event ev);
        [DllImport(Lib)] public static extern void dm_release(IntPtr c, ref Event ev);
        [DllImport(Lib)] public static extern int dm_ack(IntPtr c, ulong batchId, IntPtr[] dropped, uint nDropped);
        [DllImport(Lib)] public static extern int dm_play(IntPtr c);
        [DllImport(Lib)] public static extern int dm_pause(IntPtr c);
        [DllImport(Lib)] public static extern int dm_seek(IntPtr c, double time);
        [DllImport(Lib)] public static extern int dm_step(IntPtr c, int delta);
        [DllImport(Lib)] public static extern int dm_set_rate(IntPtr c, double rate);
        [DllImport(Lib)] public static extern int dm_set_loop(IntPtr c, int loop);
        [DllImport(Lib)] public static extern int dm_follow_live(IntPtr c, int follow);
        [DllImport(Lib)] public static extern int dm_select_project(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string project);
        [DllImport(Lib)] public static extern int dm_list_projects(IntPtr c);
        [DllImport(Lib)]
        public static extern ulong dm_put(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
                                          byte[] meta, uint metaLength, byte[] data, ulong dataLength);
        [DllImport(Lib)] public static extern ulong dm_remove_untimed(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
        [DllImport(Lib)] public static extern void dm_close(IntPtr c);
        [DllImport(Lib)] public static extern int dm_discover(ushort port, int timeoutMs, byte[] buf, UIntPtr bufLen);

        public static string Str(IntPtr p) => p == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(p) ?? "";
    }
}
