#if UNITY_EDITOR
using CoopGame.Traps;
using Unity.Netcode;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CoopGame.EditorTools.Traps
{
    /// <summary>
    /// Builds the crumbling climb rock (<see cref="CrumblingClimbRock"/>) as
    /// Assets/Prefabs/Traps/Climb/Climb_CrumblingRock.prefab and a test scene Assets/Scenes/Test/CrumblingRocks.unity:
    /// a column of rocks up to a 5 m platform, and a row of rocks across a gap between two high platforms.
    /// The prefab's "Hold" child carries the climbable collider (it never moves); "Stone" is the mesh that shakes,
    /// falls in pieces and grows back. Menu: Tools/Traps/Build Crumbling Rock. Safe to run again.
    /// </summary>
    public static class CrumblingRockBuilder
    {
        private const string Folder = "Assets/Prefabs/Traps/Climb";
        private const string PrefabPath = Folder + "/Climb_CrumblingRock.prefab";
        private const string ScenePath = "Assets/Scenes/Test/CrumblingRocks.unity";
        private const string MaterialFolder = "Assets/Prefabs/Traps/Materials";
        private const string StonePath = "Assets/Prefabs/Traps/Materials/Medieval/Medieval_Stone.mat";

        [MenuItem("Tools/Traps/Build Crumbling Rock")]
        public static void BuildMenu() => Debug.Log(BuildAll(true));

        public static string BuildAll(bool scene)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return "[CrumblingRock] Stop Play mode first.";
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets/Prefabs/Traps", "Climb");
            var rockMat = Make("Climb_CrumbleRock", new Color(.66f, .58f, .5f));
            string log = BuildPrefab(rockMat);
            AssetDatabase.SaveAssets();
            if (scene) log += "\n" + BuildTestScene();
            return log;
        }

        private static string BuildPrefab(Material rockMat)
        {
            var previous = EditorSceneManager.GetActiveScene();
            var temp = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            EditorSceneManager.SetActiveScene(temp);
            try
            {
                var root = new GameObject("Climb_CrumblingRock");
                root.AddComponent<NetworkObject>();
                var rock = root.AddComponent<CrumblingClimbRock>();
                // Climbable slab, 1.6 x 1.1 x 0.9 m: vertical faces to grip, a flat top to stand on.
                var hold = new GameObject("Hold");
                hold.transform.SetParent(root.transform, false);
                var box = hold.AddComponent<BoxCollider>();
                box.size = new Vector3(1.6f, 1.1f, .9f);
                // The mesh: a main block and two lumps, no colliders.
                var stone = new GameObject("Stone").transform;
                stone.SetParent(root.transform, false);
                Box("Block", stone, Vector3.zero, new Vector3(1.6f, 1.1f, .9f), rockMat, new Vector3(0f, 0f, 2f));
                Box("LumpL", stone, new Vector3(-.55f, .3f, -.12f), new Vector3(.6f, .55f, .8f), rockMat, new Vector3(8f, 20f, -12f));
                Box("LumpR", stone, new Vector3(.5f, -.3f, .1f), new Vector3(.7f, .5f, .75f), rockMat, new Vector3(-10f, -15f, 9f));
                var so = new SerializedObject(rock);
                so.FindProperty("_visual").objectReferenceValue = stone;
                so.ApplyModifiedPropertiesWithoutUndo();
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath, out bool ok);
                Object.DestroyImmediate(root);
                return ok ? "[CrumblingRock] built " + PrefabPath : "[CrumblingRock] FAILED " + PrefabPath;
            }
            finally
            {
                if (previous.IsValid()) EditorSceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(temp, true);
            }
        }

        private static string BuildTestScene()
        {
            var previous = EditorSceneManager.GetActiveScene().path;
            var stoneMat = AssetDatabase.LoadAssetAtPath<Material>(StonePath);
            var groundMat = Make("Climb_Ground", new Color(.45f, .72f, .38f));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            foreach (var go in scene.GetRootGameObjects()) if (go.GetComponent<Camera>() != null) Object.DestroyImmediate(go);
            var world = new GameObject("=== World ===").transform;
            Box("Field", world, new Vector3(0f, -.5f, 0f), new Vector3(40f, 1f, 40f), groundMat);
            var start = new GameObject("PlayerStart");
            start.transform.position = new Vector3(0f, 1.1f, -10f);

            // Column: four rocks stacked with gaps, up to a 5 m platform.
            for (int i = 0; i < 4; i++) Place(prefab, new Vector3(-5f, 1.1f + i * 1.25f, 0f));
            Box("ColumnTop", world, new Vector3(-5f, 5.25f, 2.2f), new Vector3(4f, .5f, 3.6f), stoneMat);

            // Traverse: two 4 m high platforms with a 6 m gap crossed on three rocks.
            Box("TraverseStart", world, new Vector3(3f, 2f, 0f), new Vector3(3f, 4f, 3f), stoneMat);
            Box("TraverseEnd", world, new Vector3(13f, 2f, 0f), new Vector3(3f, 4f, 3f), stoneMat);
            for (int i = 0; i < 3; i++) Place(prefab, new Vector3(6.2f + i * 1.8f, 3.2f, 0f));

            EditorSceneManager.SaveScene(scene, ScenePath);
            // In-scene NetworkObjects get their unique GlobalObjectIdHash from the saved scene: refresh it now that
            // the scene has a path, then save again (else every rock shares the prefab's hash and none spawns).
            var validate = typeof(NetworkObject).GetMethod("OnValidate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            foreach (var root in scene.GetRootGameObjects())
            foreach (var no in root.GetComponentsInChildren<NetworkObject>(true))
            {
                validate?.Invoke(no, null);
                EditorUtility.SetDirty(no);
            }
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene, ScenePath);
            if (!string.IsNullOrEmpty(previous)) EditorSceneManager.OpenScene(previous, OpenSceneMode.Single);
            return "[CrumblingRock] test scene " + ScenePath;
        }

        private static void Place(GameObject prefab, Vector3 position)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            go.transform.position = position;
        }

        private static Material Make(string name, Color color)
        {
            string path = MaterialFolder + "/" + name + ".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat != null) return mat;
            mat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { name = name };
            mat.SetColor("_BaseColor", color);
            AssetDatabase.CreateAsset(mat, path);
            return mat;
        }

        private static GameObject Box(string name, Transform parent, Vector3 position, Vector3 scale, Material mat,
            Vector3 euler = default)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = position;
            go.transform.localEulerAngles = euler;
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = mat;
            // Rock meshes keep no collider (the prefab's Hold collider is the climbable part); world boxes do.
            if (parent != null && parent.name == "Stone") Object.DestroyImmediate(go.GetComponent<Collider>());
            return go;
        }
    }
}
#endif
