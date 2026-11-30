// Data access (SPEC.md 17): what DMClient.GetInfo and GetValues answer.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace DataManager
{
    /// <summary>The answer for one item (SPEC.md 17.3).</summary>
    public enum DMDataStatus
    {
        /// <summary>Not asked: not connected, or the DataManager doesn't answer data access.</summary>
        Refused = -1,
        OK = 0,
        NoItem = 1,
        /// <summary>The item doesn't exist at that time.</summary>
        Absent = 2,
        /// <summary>The version in effect has another hash than the one asked for.</summary>
        Changed = 3,
        /// <summary>A cache that doesn't hold that version and can't ask its upstream.</summary>
        NotHeld = 4,
        /// <summary>An unknown array, an index out of range, or a reply too large.</summary>
        BadRequest = 5,
    }

    /// <summary>Which points GetValues reads (SPEC.md 17.3).</summary>
    public enum DMSelect
    {
        /// <summary>The point indices given.</summary>
        Points = 0,
        /// <summary>Every point of the cells given, in order.</summary>
        Cells = 1,
        /// <summary>All points; no indices.</summary>
        All = 2,
    }

    /// <summary>One array of a KeyData, from its header.</summary>
    public sealed class DMArrayInfo
    {
        public string Name;
        public int Components;              // 1 (scalar) or 3 (vector)
        public float Min = float.NaN, Max = float.NaN;   // scalars, when the header has them
    }

    /// <summary>An item's version at a time and its header (GetInfo).</summary>
    public sealed class DMItemInfo
    {
        public ulong RequestId;
        public string Key;
        public double Time;
        public DMDataStatus Status;
        public Hash128 Hash;
        public long DataLength;
        /// <summary>The header as JSON (SPEC.md 6.1); "" unless OK.</summary>
        public string Meta = "";
        /// <summary>KeyData only: the parsed header; null otherwise.</summary>
        public DMKeyDataMeta Header;

        public bool IsOK => Status == DMDataStatus.OK;
        public DMTopology Topology => (DMTopology)(Header?.meshTopology ?? 0);
        public int PointCount => Header?.num_points ?? 0;
        public int CellCount => Header?.num_cells ?? 0;

        /// <summary>Every array: scalars, then vectors.</summary>
        public DMArrayInfo[] Arrays
        {
            get
            {
                var list = new List<DMArrayInfo>();
                if (Header == null) return list.ToArray();
                for (int i = 0; i < Header.scalarArrayNames.Length; i++)
                    list.Add(new DMArrayInfo
                    {
                        Name = Header.scalarArrayNames[i],
                        Components = 1,
                        Min = i < Header.scalarMins.Length ? Header.scalarMins[i] : float.NaN,
                        Max = i < Header.scalarMaxes.Length ? Header.scalarMaxes[i] : float.NaN,
                    });
                foreach (var v in Header.vectorArrayNames) list.Add(new DMArrayInfo { Name = v, Components = 3 });
                return list.ToArray();
            }
        }

        /// <summary>Every array's name: scalars, then vectors.</summary>
        public string[] ArrayNames
        {
            get
            {
                var a = Arrays;
                var names = new string[a.Length];
                for (int i = 0; i < a.Length; i++) names[i] = a[i].Name;
                return names;
            }
        }
    }

    /// <summary>One array's values at the points read.</summary>
    public sealed class DMArrayValues
    {
        public string Name;
        public int Components;
        /// <summary>PointCount × Components floats, point by point.</summary>
        public float[] Values;

        /// <summary>The value at the i-th point read: a scalar, or a vector's x, y and z.</summary>
        public float this[int point, int component = 0] => Values[point * Components + component];
    }

    /// <summary>Values of some arrays at some points (GetValues).</summary>
    public sealed class DMValues
    {
        public ulong RequestId;
        public DMDataStatus Status;
        public Hash128 Hash;
        /// <summary>Every point was read, in order; Points is null.</summary>
        public bool All;
        public int PointCount;
        /// <summary>The points read, in order (null when All).</summary>
        public int[] Points;
        public DMArrayValues[] Arrays = new DMArrayValues[0];

        public bool IsOK => Status == DMDataStatus.OK;

        /// <summary>The array of that name, or null.</summary>
        public DMArrayValues this[string name] => Array.Find(Arrays, a => a.Name == name);
    }
}
