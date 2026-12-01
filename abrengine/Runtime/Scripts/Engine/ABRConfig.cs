/* ABRConfig.cs
 *
 * Copyright (c) 2021 University of Minnesota
 * Authors: Bridger Herman <herma582@umn.edu>
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Net.Http;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using System.Diagnostics.Tracing;

namespace IVLab.ABREngine
{
    /// <summary>
    /// This Scriptable Object controls the ABR configuration before startup. On
    /// engine startup, a copy is instantiated for use at runtime.
    /// </summary>
    /// 
    [CreateAssetMenu(fileName = "ABRConfig", menuName = "ABR/ABR Configuration")]
    public class ABRConfig : ScriptableObject
    { 

        private static ABRConfig _instance;
        public static ABRConfig Instance
        {
            get
            {
                if (_instance != null) return _instance;

                // Load by type name, e.g., "GameSettings" -> Assets/Resources/GameSettings.asset
                _instance = Resources.Load<ABRConfig>(typeof(ABRConfig).Name);

                if (_instance == null)
                {
                    Debug.LogError(
                        $"ScriptableSingleton<{typeof(ABRConfig).Name}>: No asset found in Resources.\n" +
                        $"Create one via CreateAssetMenu and place it at:\n" +
                        $"Assets/Resources/{typeof(ABRConfig).Name}.asset"
                    );
                }

                return _instance;
            }
        }
        bool IsInitialized = false;

        public string abr_root{get; set;} = null;
        
        [System.Serializable]
        public class jvector
        {
            public float x;
            public float y;
            public float z;
        };

        /// <summary>
        /// Where ABR gets its data: a DataManager (see SPEC.md in the
        /// DataManager repository). With `store` set, a local store is served
        /// in-process; otherwise ABR connects to `host`, or with `discovery`
        /// on, to the one DataManager announcing on the LAN. ABR follows a
        /// DataManager state, which holds the ABR state and names the data.
        /// </summary>
        [System.Serializable]
        public class DataManagerOptions
        {
            [Tooltip("DataManager host. Empty: use discovery (if on) or the local store.")]
            public string host = "";
            public int port = 9010;
            [Tooltip("DataManager state to follow, e.g. `Demo`. Empty: the DataManager's current state.")]
            public string state = "";
            [Tooltip("Serve this local store in-process instead of connecting (relative paths are relative to ABR_ROOT).")]
            public string store = "";
            [Tooltip("With a store: it caches the DataManager at host (or found by discovery), and is shown from while that can't be reached.")]
            public bool cache = false;
            [Tooltip("Ask for compressed data (worth it on Wi-Fi; not for a DataManager on this machine).")]
            public bool compress = false;
            [Tooltip("With no host or store: connect to the one DataManager announcing on the LAN.")]
            public bool discovery = false;
            public int discoveryPort = 9011;
            [Tooltip("Move to the newest time whenever new data is written.")]
            public bool followLive = false;
            [Tooltip("Center the data and scale its longest axis to -1..1, from the Bounds/domain of the projects it uses, instead of using center and scale.")]
            public bool fitToBounds = false;
            [Tooltip("Keep every array of every item. Off: only the arrays the state uses are kept, and others are read from the DataManager when a style change needs them (SPEC.md 17.7).")]
            public bool keepAllArrays = false;
        };

        [System.Serializable]
        public class ExternalConfiguration
        {
            public string mediaDirectory;
            public string serverURL;     
            public string stateFile;     
            public jvector center;
            public jvector rotation;
            public double scale;
            public jvector defaultColor;
            public jvector hiliteColor;
            public jvector nanColor;
            public DataManagerOptions dataManager;
        };

        [Header("Common Configuration Options (hover for more info)")]

        /// <summary>
        ///     Local path to look for datasets and visassets at. Default:
        ///     Application.persistentDataPath
        /// </summary>
        [Tooltip("Location on this computer where VisAssets and Datasets are located. Relative paths (e.g. `../media`) are also acceptable.")]
        public string mediaPath;

        /// <summary>
        ///     If not getting the state from a file, this identifies what server to connect to.
        ///     If provided, ABR will try to register with the server immediately upon startup. 
        ///     Default: null
        /// </summary>
        [Tooltip("Full URL of the ABR server / visualization manager that this app should connect to. Leave blank for no server.")]
        public string serverUrl;        
        
        /// <summary>
        ///     If not from a server, load a state from a local file.  Default: null
        /// </summary>
        [Tooltip("Full filepath of statefile / visualization manager that this app should connect to. Leave blank for no server.")]
        public string stateFile;

        /// <summary>
        /// Load a state from resources on ABREngine startup
        /// </summary>
        [Tooltip("Load a state from Resources or StreamingAssets folder on ABREngine startup. Example: `testState.json` Leave blank for no startup state.")]
        public string loadStateOnStart;

        [Header("Styling Defaults")]

        /// <summary>
        ///     The default prefab to look for in any resources folder
        /// </summary>
        [Tooltip("Default shape/color for glyphs in the Glyph layer")]
        public GameObject defaultGlyph;

        [Tooltip("Default color for geometries that have not had a colormap applied yet")]
        public Color defaultColor;

        [Tooltip("Color for highlighted geometries")]
        public Color hiliteColor;

        [Tooltip("Give surfaces, ribbons and glyphs colliders, so they can be picked with a ray. " +
                 "Building them takes most of an update for large data. Can be changed while running: ABREngine.Instance.Picking.")]
        public bool picking = true;

        [Tooltip("Default color for NaN values")]
        public Color defaultNanColor;

        [Tooltip("Default texture for NaN values on surfaces")]
        public Texture2D defaultNanTexture;

        [Tooltip("Default line texture for NaN values on ribbons")]
        public Texture2D defaultNanLine;

        [Header("Network-Based VisAssets and Data Configuration")]

        /// <summary>
        ///     What server to obtain VisAssets from, if any. If none provided,
        ///     ABR will assume that everything is in Unity's persistentData
        ///     path. If server is provided and resource doesn't exist in
        ///     persistentData, it will be downloaded. Default: null
        /// </summary>
        [Tooltip("Server to load VisAssets from (e.g. `http://192.168.137.1:8000/media/visassets`")]
        public string visAssetServerUrl;

        [Header("Data")]
        [Tooltip("DataManager connection (see SPEC.md in the DataManager repository)")]
        public DataManagerOptions dataManager = new DataManagerOptions();

        public double scale;
        public Vector3 center;
        public Vector3 rotation;

        /// <summary>Which ParaView axis is up in the data.</summary>
        public enum DataUpAxis { Y, Z }

        [Tooltip("Which ParaView axis is up in the data. Z (the convention, DataManager SPEC.md 4, and PVLink's default): ParaView +Z (height) becomes Unity +Y (up) and ParaView +Y becomes Unity +Z (forward). Y: for data made Y-up, shown without the turn.")]
        public DataUpAxis upAxis = DataUpAxis.Z;

        [Header("Glyph level of detail")]
        [Tooltip("Most glyph triangles to draw per frame, all glyph impressions together; coarser glyph LODs keep them under it (see GlyphLod). 0: 1.2 million on mobile platforms such as Quest, no limit elsewhere. -1: no limit.")]
        public int glyphTriangleBudget = 0;

        [Tooltip("Lower the glyph triangle budget while frames take longer than the display allows, and raise it back after a while at full frame rate")]
        public bool glyphLodFollowsFrameTime = true;

        /// <summary>
        ///     Default bounds for datasets when showing (in Unity world coordinates)
        /// </summary>
        //[Tooltip("Unity world-space container to automatically 'squish' all data into to avoid overflowing Unity coordinates")]
        //public Bounds dataContainer = new Bounds(new Vector3(0, 0, 0), new Vector3(2, 2, 2));

        /// <summary>
        /// Override transform matrices for specific data impression groups.
        /// This is useful to change the data-to-Unity mapping if you need more
        /// fine-grained control than the auto-data-container gives you.
        /// </summary>
        [Tooltip("Unity world-space container to 'squish' all data into to avoid overflowing Unity coordinates")]
        public List<GroupToDataMatrixOverrideFields> overrideGroupToDataMatrices;


        /// <summary>
        ///     The Json Schema to use for validation of ABR states
        /// </summary>
        public JSchema Schema { get; private set; } 
 
        /// <summary>
        ///     Schema to use for internally grabbing default values
        /// </summary>
        public JObject SchemaJson { get; private set; }

        /// <summary>
        ///     Actual URI-ified URL of the server that ABR should connect to
        /// </summary>
        public Uri ServerUrl { get => new Uri(serverUrl); }

        /// <summary>
        /// Where to find the Schema online
        /// </summary>
        private const string SchemaUrl = "https://raw.githubusercontent.com/ivlab/abr-schema/master/";
        private string schemaName = "ABRSchema_0-2-0.json";

        void Reset()
        {
            mediaPath = Application.persistentDataPath;
            serverUrl = "";
            stateFile = "";
            loadStateOnStart = "";

            defaultGlyph = Resources.Load<GameObject>("DefaultSphere");
            defaultGlyph.SetActive(false);
            defaultColor = Color.white;
            defaultNanColor = Color.yellow;
            hiliteColor = Color.red;

            defaultNanTexture = null;
            defaultNanLine = null;

            visAssetServerUrl = "";
            dataManager = new DataManagerOptions();

            overrideGroupToDataMatrices = new List<GroupToDataMatrixOverrideFields>();
        }

 
// NOTE: tried doing this in the creator but the initialization 
// with the values from the asset file happens after the ctor.

        public void Setup(string _abr_root = null)
        {

            // Check for a backed up schema
            string backupSchemaDir = Path.Combine(Application.streamingAssetsPath, "schemas");
            string backupSchema = null;
            try
            {
                List<string> schemas = Directory.GetFiles(backupSchemaDir).Where(f => f.EndsWith(".json")).ToList();
                schemas.Sort();
                schemas.Reverse();
                backupSchema = schemas[0];
            }
            catch
            {
                Debug.LogErrorFormat("Unable to find a backup schema in {0}", backupSchemaDir);
            }

            if (backupSchema != null)
            {
                backupSchema = Path.Combine(backupSchemaDir, backupSchema);
            }

            // Load the schema
            HttpResponseMessage resp = null;
            string schemaContents = null;
            try
            {
                var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(3));
                resp = ABREngine.httpClient.GetAsync(SchemaUrl + schemaName, timeout.Token).Result;
            }
            catch (Exception e)
            {
                Debug.LogFormat("Unable to load schema from {0}: {1}", SchemaUrl + schemaName, e.GetBaseException().Message);
            }
            if (resp == null || !resp.IsSuccessStatusCode)
            {
                // The copy built into the package: StreamingAssets cannot be
                // listed on Android, and a device may have no internet.
                TextAsset bundled = Resources.Load<TextAsset>(System.IO.Path.GetFileNameWithoutExtension(schemaName));
                if (bundled != null)
                {
                    schemaContents = bundled.text;
                }
                else
                {
                    Debug.LogErrorFormat("Unable to load schema from {0}, using backup schema {1}", SchemaUrl + schemaName, backupSchema);
                    using (StreamReader reader = new StreamReader(backupSchema))
                    {
                        schemaContents = reader.ReadToEnd();
                    }
                }
            }
            else
            {
                schemaContents = (resp.Content.ReadAsStringAsync().Result);
            }

            Schema = JSchema.Parse(schemaContents);
            if (Schema == null)
            {
                Debug.LogErrorFormat("Unable to parse schema `{0}`.", schemaName);
                return;
            }
            if (Schema.Valid ?? false)
            {
                Debug.LogErrorFormat("Schema `{0}` is invalid.", schemaName);
                return;
            }
            SchemaJson = JObject.Parse(schemaContents);

            // Save a copy if needed
            bool needBackup = true;
            if (backupSchema != null) {
                using (StreamReader reader = new StreamReader(backupSchema))
                {
                    string bakContents = reader.ReadToEnd();
                    if (bakContents == schemaContents)
                    {
                        needBackup = false;
                    }
                }
            }
            if (needBackup)
            {
                // Best-effort only: on Android, streamingAssetsPath lives
                // inside the read-only APK, so writing here always throws.
                // That must not be allowed to abort Setup() (and thus
                // Awake()) -- everything after Setup() in ABREngine.Awake(),
                // including embedded DataStore startup, depends on this
                // returning normally.
                try
                {
                    string schemaName = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture).Replace(":", "_") + ".json";
                    if (!Directory.Exists(backupSchemaDir))
                    {
                        Directory.CreateDirectory(backupSchemaDir);
                    }
                    string schemaBakPath = Path.Combine(backupSchemaDir, schemaName);
                    using (StreamWriter writer = new StreamWriter(schemaBakPath))
                    {
                        writer.Write(schemaContents);
                    }
                    Debug.Log("Saved backup schema to " + schemaBakPath);
                }
                catch (Exception e)
                {
                    Debug.LogFormat("Unable to save backup schema to {0}: {1}", backupSchemaDir, e.Message);
                }
            }

            Debug.LogFormat("Using ABR Schema, version {0}", SchemaJson["properties"]["version"]["default"]);

            if (_abr_root == null) 
                abr_root = _abr_root;

            var args = System.Environment.GetCommandLineArgs();
            for (var i = 1; i < args.Length; i++)
            {
                if (args[i].Equals("-ABRConfig"))
                {
                    abr_root = args[i+1];
                    break;
                }
            }

            if (string.IsNullOrEmpty(abr_root))
            {
                abr_root = Environment.GetEnvironmentVariable("ABR_ROOT");
            }

            if (string.IsNullOrEmpty(abr_root))
            {
                abr_root = Application.dataPath;
                if (Application.platform == RuntimePlatform.OSXPlayer) 
                {
                    abr_root = abr_root + "/../../";
                }
                else if (Application.platform == RuntimePlatform.WindowsPlayer) 
                {
                    abr_root = abr_root + "/../";
                }
                //abr_root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }


            string cfgFile = Path.Combine(abr_root, "abr.json");
            
            try
            {
                StreamReader reader = new StreamReader(cfgFile);
                string json = reader.ReadToEnd();
                ExternalConfiguration cfg = new ExternalConfiguration();

                //cfg.defaultColor = new jvector() { x = 1.0f, y = 1.0f, z = 1.0f };
                
                cfg.defaultColor = new jvector() { x = defaultColor.r, y = defaultColor.g, z = defaultColor.b };
                cfg.hiliteColor = new jvector() { x = hiliteColor.r, y = hiliteColor.g, z = hiliteColor.b };
                cfg.nanColor = new jvector() { x = defaultNanColor.r, y = defaultNanColor.g, z = defaultNanColor.b };   

                JsonConvert.PopulateObject(json, cfg);
                Debug.Log("Using external configuration file: " + cfgFile);

                // First, so a missing field below cannot leave ABR without its data source.
                if (cfg.dataManager != null)
                {
                    dataManager = cfg.dataManager;
                }

                mediaPath = cfg.mediaDirectory;
                serverUrl = cfg.serverURL;
                stateFile = cfg.stateFile;
                center = new Vector3(cfg.center.x, cfg.center.y, cfg.center.z);
                rotation = new Vector3(cfg.rotation.x, cfg.rotation.y, cfg.rotation.z);
                scale = cfg.scale;
                defaultColor = new Color(cfg.defaultColor.x, cfg.defaultColor.y, cfg.defaultColor.z)    ;
                hiliteColor = new Color(cfg.hiliteColor.x, cfg.hiliteColor.y, cfg.hiliteColor.z);
                defaultNanColor = new Color(cfg.nanColor.x, cfg.nanColor.y, cfg.nanColor.z);

                if (mediaPath.StartsWith("ABR_ROOT"))
                    mediaPath = abr_root + mediaPath.Substring(8);

                if (stateFile.StartsWith("ABR_ROOT"))
                    stateFile = abr_root + stateFile.Substring(8);
                
                if (!System.IO.Path.IsPathRooted(mediaPath))
                {
                    mediaPath = Path.Combine(abr_root, mediaPath);
                }
            }
            catch (Exception e)
            {
                _ = e;
            }

        }

        public override string ToString()
        {
            JsonSerializerSettings settings = new JsonSerializerSettings();
            settings.ReferenceLoopHandling = ReferenceLoopHandling.Ignore;
            return JsonConvert.SerializeObject(this, Formatting.Indented, settings);
        }

        /// <summary>
        ///     Get the default primitive value for a particular data
        ///     impression's parameter
        /// </summary>
        public T GetInputValueDefault<T>(string plateName, string inputName)
        where T : IPrimitive
        {
            if (SchemaJson == null)
            {
                Debug.LogErrorFormat("Schema is null, cannot get default value {0}", inputName);
                return default(T);
            }
            string primitiveValue = SchemaJson["definitions"]["Plates"][plateName]["properties"][inputName]["properties"]["inputValue"]["default"].ToString();
            
            Type inputType = typeof(T);
            ConstructorInfo inputCtor =
                inputType.GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public,
                    null,
                    CallingConventions.HasThis,
                    new Type[] { typeof(string) },
                    null
            );
            string[] args = new string[] { primitiveValue };
            try
            {
                T primitive = (T) inputCtor?.Invoke(args);
                return primitive;
            }
            catch (Exception)
            {
                Debug.LogErrorFormat("Unable to create primitive {0} using value `{1}`, using default value", inputType.ToString(), primitiveValue);
                return default(T);
            }
        }

        /// <summary>
        ///     Obtain a full list of all inputs available to this plate
        /// </summary>
        public string[] GetInputNames(string plateName)
        {
            if (SchemaJson == null)
            {
                Debug.LogErrorFormat("Schema is null, cannot get input names for {0}", plateName);
                return new string[0];
            }
            Dictionary<string, JToken> inputList = SchemaJson["definitions"]["Plates"][plateName]["properties"].ToObject<Dictionary<string, JToken>>();
            return inputList.Keys.ToArray();
        }


        /// <summary>
        /// Global access to constants in the ABR Engine
        /// </summary>
        public static class Consts
        {
            /// <summary>
            /// VisAsset folder within media folder
            /// </summary>
            public const string VisAssetFolder = "visassets";

            /// <summary>
            /// Dataset folder within media folder
            /// </summary>
            public const string DatasetFolder = "datasets";

            /// <summary>
            /// Default name for the media folder
            /// </summary>
            public const string MediaFolder = "media";

            /// <summary>
            /// Name of VisAsset JSON specifier
            /// </summary>
            public const string VisAssetJson = "artifact.json";
        }

        [System.Serializable]
        public class GroupToDataMatrixOverrideFields
        {
            [Header("Dataset path or Group name or UUID to affect (specify one)")]
            [Tooltip("Dataset path to affect with this matrix")]
            public string datasetPath;
            [Tooltip("Name of the group to affect with this matrix")]
            public string groupName;
            [Tooltip("UUID of the group to affect with this matrix")]
            public string groupUuid;
            [Tooltip("4x4 transformation matrix to modify the `GroupToDataMatrix` of this group")]
            public Matrix4x4 groupToDataMatrix = Matrix4x4.identity;
        }
    }
}
