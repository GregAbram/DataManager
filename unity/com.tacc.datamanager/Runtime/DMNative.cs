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
                         EvTimeState = 5, EvBatchBegin = 6, EvManifest = 7, EvItem = 8,
                         EvBatchEnd = 9, EvProjectList = 10, EvPutStored = 11, EvState = 12,
                         EvStateList = 13, EvTimeRange = 14, EvDataNotice = 15, EvUpstreamStatus = 16,
                         EvInfo = 17, EvValues = 18;

        public const uint WantCompression = 1, ControlOnly = 2;

        // Mirrors dm_event (168 bytes on 64-bit targets; checked at startup).
        [StructLayout(LayoutKind.Sequential)]
        public struct Event
        {
            public int type;
            public int code;
            public ulong batch_id;
            public double time;
            public double time_max;
            public IntPtr key;
            public ulong hash0, hash1;          // uint8_t hash[16]
            public IntPtr meta;
            public uint meta_length;
            public IntPtr data;
            public ulong data_length;
            public uint count;
            public IntPtr keys;
            public IntPtr hashes;
            public IntPtr times;
            public IntPtr message;
            public IntPtr internal_;
            // VALUES (SPEC.md 17), after internal_ in dm_event.
            public uint point_count;
            public IntPtr points;       // uint32_t[point_count], or NULL for all points
            public IntPtr components;   // uint8_t[count]
            public IntPtr values;       // const float*[count]
        }

        [DllImport(Lib)] public static extern IntPtr dm_version();
        [DllImport(Lib)] public static extern uint dm_event_size();

        [DllImport(Lib)]
        public static extern IntPtr dm_connect([MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port,
                                               [MarshalAs(UnmanagedType.LPUTF8Str)] string state,
                                               [MarshalAs(UnmanagedType.LPUTF8Str)] string peerName,
                                               [MarshalAs(UnmanagedType.LPUTF8Str)] string token, uint flags);

        [DllImport(Lib)]
        public static extern IntPtr dm_open_store([MarshalAs(UnmanagedType.LPUTF8Str)] string storePath,
                                                  [MarshalAs(UnmanagedType.LPUTF8Str)] string state,
                                                  byte[] err, UIntPtr errLen);

        [DllImport(Lib)]
        public static extern IntPtr dm_open_store_upstream([MarshalAs(UnmanagedType.LPUTF8Str)] string storePath,
                                                           [MarshalAs(UnmanagedType.LPUTF8Str)] string state,
                                                           [MarshalAs(UnmanagedType.LPUTF8Str)] string upstreamHost,
                                                           ushort upstreamPort, ushort discoveryPort,
                                                           byte[] err, UIntPtr errLen);

        [DllImport(Lib)] public static extern int dm_poll(IntPtr c, ref Event ev);
        [DllImport(Lib)] public static extern void dm_release(IntPtr c, ref Event ev);
        [DllImport(Lib)] public static extern int dm_ack(IntPtr c, ulong batchId, IntPtr[] dropped, uint nDropped);
        [DllImport(Lib)] public static extern int dm_set_items(IntPtr c, IntPtr[] items, uint n);
        [DllImport(Lib)] public static extern ulong dm_get_time_range(IntPtr c, IntPtr[] items, uint n);
        [DllImport(Lib)] public static extern int dm_move_to(IntPtr c, double time);
        [DllImport(Lib)] public static extern int dm_sweep(IntPtr c, double t0, double t1, uint intervals, double perSecond, int mode);
        [DllImport(Lib)] public static extern int dm_set_state(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string state);
        [DllImport(Lib)]
        public static extern ulong dm_save_state(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string state,
                                                 [MarshalAs(UnmanagedType.LPUTF8Str)] string json);
        [DllImport(Lib)] public static extern ulong dm_set_current_state(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string state);
        [DllImport(Lib)] public static extern ulong dm_delete_state(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string state);
        [DllImport(Lib)] public static extern int dm_list_states(IntPtr c);
        [DllImport(Lib)] public static extern int dm_list_projects(IntPtr c);
        [DllImport(Lib)]
        public static extern ulong dm_put(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
                                          byte[] meta, uint metaLength, byte[] data, ulong dataLength);
        [DllImport(Lib)] public static extern ulong dm_remove_untimed(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
        // Data access (SPEC.md 17). hashes/hash: 16 bytes each, or null for "any version".
        [DllImport(Lib)] public static extern ulong dm_get_info(IntPtr c, IntPtr[] keys, double[] times, byte[] hashes, uint n);
        [DllImport(Lib)]
        public static extern ulong dm_get_values(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, double time,
                                                 byte[] hash, IntPtr[] arrays, uint nArrays, int select,
                                                 uint[] indices, uint n);
        [DllImport(Lib)] public static extern void dm_close(IntPtr c);
        [DllImport(Lib)] public static extern int dm_discover(ushort port, int timeoutMs, byte[] buf, UIntPtr bufLen);

        public static string Str(IntPtr p) => p == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(p) ?? "";
    }
}
