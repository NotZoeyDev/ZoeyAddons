using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;

namespace ZoeyAddons.FingerWrap
{
    /// <summary>
    /// Tools > FingerWrap: installs the FingerWrap module on an avatar whose hands carry VRCFury SPS sockets.
    /// Solves the wrap poses for that avatar (FingerWrapRig.Build), writes its controller into
    /// Assets/FingerWrap/&lt;avatar&gt;/, and wires a VRCFury FullController that reads the sockets' depth and plug radius.
    /// On a prefab instance it writes into the prefab asset by default, so every instance and variant inherits it.
    ///
    /// Requirements: VRCFury (SPS sockets + FullController).
    /// The FullController is written through VRCFury's internal model by reflection; a VRCFury update that
    /// renames FullController / InjectParamEntry fields breaks Apply with a named error, not silently.
    /// </summary>
    public class FingerWrapInstaller : EditorWindow
    {
        const string GeneratedRoot = "Assets/FingerWrap";
        // A hand socket is taken as that hand's when its entrance sits within this distance of the hand bone (metres,
        // scaled by the avatar root's scale).
        const float HandSocketReach = 0.15f;

        VRCAvatarDescriptor avatar;
        Transform leftSocket, rightSocket;
        bool intoPrefab = true;
        string lastLog = "";
        Vector2 scroll;

        [MenuItem("Tools/FingerWrap/Open Installer", false, 0)]
        static void Open()
        {
            var w = GetWindow<FingerWrapInstaller>("FingerWrap");
            w.TakeSelection();
        }

        [MenuItem("Tools/FingerWrap/Apply to Selected Avatar", false, 20)]
        static void ApplySelected()
        {
            var desc = SelectedAvatar();
            if (desc == null) { EditorUtility.DisplayDialog("FingerWrap", "Select an avatar (or anything inside one) first.", "OK"); return; }
            var (l, r, note) = DetectSockets(desc);
            if (l == null || r == null) { EditorUtility.DisplayDialog("FingerWrap", note, "OK"); return; }
            var log = Apply(desc, l, r, PrefabUtility.IsPartOfPrefabInstance(desc.gameObject));
            Debug.Log("[FingerWrap] " + log);
            EditorUtility.DisplayDialog("FingerWrap", FirstLines(log, 12), "OK");
        }

        [MenuItem("Tools/FingerWrap/Apply to Selected Avatar", true)]
        static bool ApplySelectedValid() => SelectedAvatar() != null && !EditorApplication.isPlayingOrWillChangePlaymode;

        static VRCAvatarDescriptor SelectedAvatar() =>
            Selection.activeGameObject != null ? Selection.activeGameObject.GetComponentInParent<VRCAvatarDescriptor>(true) : null;

        void TakeSelection()
        {
            var desc = SelectedAvatar();
            if (desc == null) return;
            avatar = desc;
            var (l, r, _) = DetectSockets(desc);
            leftSocket = l;
            rightSocket = r;
            intoPrefab = PrefabUtility.IsPartOfPrefabInstance(desc.gameObject);
        }

        void OnSelectionChange() { if (avatar == null) { TakeSelection(); Repaint(); } }

        void OnGUI()
        {
            EditorGUILayout.HelpBox(
                "Wraps the avatar's fingers around SPS plugs entering its hand sockets. Needs a VRCFury SPS socket on each hand.",
                MessageType.None);

            EditorGUI.BeginChangeCheck();
            avatar = (VRCAvatarDescriptor)EditorGUILayout.ObjectField("Avatar", avatar, typeof(VRCAvatarDescriptor), true);
            if (EditorGUI.EndChangeCheck() && avatar != null)
            {
                var (l, r, _) = DetectSockets(avatar);
                leftSocket = l;
                rightSocket = r;
                intoPrefab = PrefabUtility.IsPartOfPrefabInstance(avatar.gameObject);
            }

            leftSocket = (Transform)EditorGUILayout.ObjectField("Left hand socket", leftSocket, typeof(Transform), true);
            rightSocket = (Transform)EditorGUILayout.ObjectField("Right hand socket", rightSocket, typeof(Transform), true);
            if (avatar != null && GUILayout.Button("Detect sockets"))
            {
                var (l, r, note) = DetectSockets(avatar);
                leftSocket = l;
                rightSocket = r;
                lastLog = note;
            }

            bool isInstance = avatar != null && PrefabUtility.IsPartOfPrefabInstance(avatar.gameObject);
            using (new EditorGUI.DisabledScope(!isInstance))
                intoPrefab = EditorGUILayout.Toggle(new GUIContent("Write into prefab asset",
                    "Install into the prefab this avatar is an instance of, so every instance and variant gets it. " +
                    "Off: install on this scene object only."), isInstance && intoPrefab);
            if (avatar != null)
                EditorGUILayout.LabelField("Output", OutputFolder(avatar, isInstance && intoPrefab), EditorStyles.miniLabel);

            string problem = Validate(avatar, leftSocket, rightSocket);
            if (problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);

            using (new EditorGUI.DisabledScope(problem != null || EditorApplication.isPlayingOrWillChangePlaymode))
            {
                if (GUILayout.Button("Apply", GUILayout.Height(28)))
                    lastLog = Apply(avatar, leftSocket, rightSocket, isInstance && intoPrefab);
                if (GUILayout.Button("Remove from avatar"))
                    lastLog = Remove(avatar, isInstance && intoPrefab);
            }

            if (!string.IsNullOrEmpty(lastLog))
            {
                scroll = EditorGUILayout.BeginScrollView(scroll);
                EditorGUILayout.TextArea(lastLog, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.EndScrollView();
            }
        }

        static string Validate(VRCAvatarDescriptor desc, Transform l, Transform r)
        {
            if (desc == null) return "Pick an avatar.";
            var anim = desc.GetComponent<Animator>();
            if (anim == null || anim.avatar == null || !anim.avatar.isHuman) return "The avatar needs a humanoid Animator.";
            if (l == null || r == null) return "Both hand sockets are needed.";
            if (FingerWrapRig.SocketFrame.From(l) == null) return l.name + " has no VRCFury SPS socket.";
            if (FingerWrapRig.SocketFrame.From(r) == null) return r.name + " has no VRCFury SPS socket.";
            if (!l.IsChildOf(desc.transform) || !r.IsChildOf(desc.transform)) return "Both sockets must be inside the avatar.";
            return null;
        }

        /// <summary>Nearest SPS socket to each hand bone, within reach.</summary>
        public static (Transform left, Transform right, string note) DetectSockets(VRCAvatarDescriptor desc)
        {
            var anim = desc.GetComponent<Animator>();
            if (anim == null || anim.avatar == null || !anim.avatar.isHuman) return (null, null, "The avatar needs a humanoid Animator.");
            var sockets = desc.GetComponentsInChildren<MonoBehaviour>(true)
                .Where(c => c != null && c.GetType().FullName == FingerWrapRig.SocketTypeName)
                .Select(c => (t: c.transform, frame: FingerWrapRig.SocketFrame.From(c.transform).Value))
                .ToList();
            float reach = HandSocketReach * desc.transform.lossyScale.x;
            Transform Nearest(HumanBodyBones bone)
            {
                var hand = anim.GetBoneTransform(bone);
                if (hand == null) return null;
                return sockets.Where(s => Vector3.Distance(s.frame.position, hand.position) <= reach)
                    .OrderBy(s => Vector3.Distance(s.frame.position, hand.position))
                    .Select(s => s.t).FirstOrDefault();
            }
            var l = Nearest(HumanBodyBones.LeftHand);
            var r = Nearest(HumanBodyBones.RightHand);
            var note = $"Found {sockets.Count} SPS socket(s). Left hand: {(l ? l.name : "none")}. Right hand: {(r ? r.name : "none")}.";
            if (l == null || r == null) note += $" A hand socket must sit within {HandSocketReach * 100:F0} cm of the hand bone; assign it by hand otherwise.";
            return (l, r, note);
        }

        static string OutputFolder(VRCAvatarDescriptor desc, bool intoPrefab)
        {
            string name = intoPrefab
                ? Path.GetFileNameWithoutExtension(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(PrefabUtility.GetOutermostPrefabInstanceRoot(desc.gameObject)))
                : desc.gameObject.name;
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return GeneratedRoot + "/" + name.Trim();
        }

        static string RelPath(Transform root, Transform t)
        {
            var parts = new System.Collections.Generic.List<string>();
            for (var x = t; x != root; x = x.parent) parts.Insert(0, x.name);
            return string.Join("/", parts);
        }

        /// <summary>Installs (or re-installs) FingerWrap. Returns a log; failures start with "FAIL".</summary>
        public static string Apply(VRCAvatarDescriptor desc, Transform leftSocket, Transform rightSocket, bool intoPrefab)
        {
            var problem = Validate(desc, leftSocket, rightSocket);
            if (problem != null) return "FAIL: " + problem;
            var folder = OutputFolder(desc, intoPrefab);
            if (!intoPrefab) return Install(desc.gameObject, leftSocket, rightSocket, folder, null);

            var instRoot = PrefabUtility.GetOutermostPrefabInstanceRoot(desc.gameObject);
            var assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instRoot);
            string avatarPath = RelPath(instRoot.transform, desc.transform);
            string lPath = RelPath(instRoot.transform, leftSocket), rPath = RelPath(instRoot.transform, rightSocket);
            var contents = PrefabUtility.LoadPrefabContents(assetPath);
            try
            {
                var avatarRoot = avatarPath.Length == 0 ? contents.transform : contents.transform.Find(avatarPath);
                var l = contents.transform.Find(lPath);
                var r = contents.transform.Find(rPath);
                if (avatarRoot == null || l == null || r == null)
                    return $"FAIL: the avatar or a socket is not part of {assetPath} (added only in the scene?). " +
                           "Untick \"Write into prefab asset\" to install on the scene object, or apply the socket to the prefab first.";
                return Install(avatarRoot.gameObject, l, r, folder, assetPath, contents);
            }
            finally { PrefabUtility.UnloadPrefabContents(contents); }
        }

        static string Install(GameObject avatarRoot, Transform leftSocket, Transform rightSocket, string folder, string prefabPath, GameObject prefabContents = null)
        {
            var log = new StringBuilder();
            Directory.CreateDirectory(folder);
            var controllerPath = folder + "/FingerWrap.controller";

            EditorUtility.DisplayProgressBar("FingerWrap", "Solving wrap poses for " + avatarRoot.name, 0.2f);
            try
            {
                var res = FingerWrapRig.Build(avatarRoot, FingerWrapRig.SocketFrame.From(leftSocket).Value,
                    FingerWrapRig.SocketFrame.From(rightSocket).Value, controllerPath);
                log.AppendLine(res);
                if (!res.StartsWith("OK")) return "FAIL: " + res;
                var ctrl = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(controllerPath);
                if (ctrl == null) return "FAIL: controller missing at " + controllerPath + "\n" + log;

                EditorUtility.DisplayProgressBar("FingerWrap", "Wiring VRCFury FullController", 0.85f);
                var module = avatarRoot.transform.Find(FingerWrapRig.ModuleName).gameObject;
                WireFullController(module, ctrl, leftSocket.gameObject, rightSocket.gameObject);

                if (prefabPath != null) PrefabUtility.SaveAsPrefabAsset(prefabContents, prefabPath);
                else EditorSceneManager.MarkSceneDirty(avatarRoot.scene);

                log.Insert(0, $"Installed on {avatarRoot.name} " +
                              $"({(prefabPath != null ? "prefab " + prefabPath : "scene object")}): " +
                              $"{module.GetComponentsInChildren<VRCRotationConstraint>(true).Length} finger constraints, " +
                              $"{module.GetComponentsInChildren<VRCContactReceiver>(true).Length} side sensors. Assets: {folder}\n");
                return log.ToString();
            }
            finally { EditorUtility.ClearProgressBar(); }
        }

        static string Remove(VRCAvatarDescriptor desc, bool intoPrefab)
        {
            if (desc == null) return "FAIL: pick an avatar.";
            if (!intoPrefab)
            {
                var m = desc.transform.Find(FingerWrapRig.ModuleName);
                if (m == null) return "Nothing to remove on " + desc.name + ".";
                Undo.DestroyObjectImmediate(m.gameObject);
                return "Removed FingerWrap from the scene object " + desc.name + ". Generated assets are kept.";
            }
            var instRoot = PrefabUtility.GetOutermostPrefabInstanceRoot(desc.gameObject);
            var assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instRoot);
            var avatarPath = RelPath(instRoot.transform, desc.transform);
            var contents = PrefabUtility.LoadPrefabContents(assetPath);
            try
            {
                var root = avatarPath.Length == 0 ? contents.transform : contents.transform.Find(avatarPath);
                var m = root != null ? root.Find(FingerWrapRig.ModuleName) : null;
                if (m == null) return "Nothing to remove in " + assetPath + " (it may have been added on the scene object only).";
                Object.DestroyImmediate(m.gameObject);
                PrefabUtility.SaveAsPrefabAsset(contents, assetPath);
                return "Removed FingerWrap from " + assetPath + ". Generated assets are kept.";
            }
            finally { PrefabUtility.UnloadPrefabContents(contents); }
        }

        /// <summary>One VRCFury FullController on the module root: the controller, and per hand the
        /// socket's depth and plug radius injected into FingerWrap/&lt;L|R&gt;/Depth and /PlugRadius.</summary>
        static void WireFullController(GameObject module, RuntimeAnimatorController ctrl, GameObject leftSocket, GameObject rightSocket)
        {
            System.Type T(string n) => System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(n)).FirstOrDefault(x => x != null)
                                      ?? throw new System.Exception("VRCFury type " + n + " not found");
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var furyT = T("VF.Model.VRCFury");
            var fcT = T("VF.Model.Feature.FullController");
            var gcT = T("VF.Model.GuidController");
            var ceT = fcT.GetNestedType("ControllerEntry", any);
            var ipT = fcT.GetNestedType("InjectParamEntry", any);
            System.Reflection.FieldInfo F(System.Type t, string n) => t.GetField(n) ?? throw new System.Exception($"VRCFury field {t.Name}.{n} not found");

            foreach (var c in module.GetComponents(furyT)) Object.DestroyImmediate(c);
            var fury = module.AddComponent(furyT);
            var fc = System.Activator.CreateInstance(fcT, true);

            var gc = System.Activator.CreateInstance(gcT, true);
            F(gcT, "objRef").SetValue(gc, ctrl);
            F(gcT, "id").SetValue(gc, "");
            var ce = System.Activator.CreateInstance(ceT, true);
            F(ceT, "controller").SetValue(ce, gc);
            ((IList)F(fcT, "controllers").GetValue(fc)).Add(ce);

            var inject = (IList)F(fcT, "injectParams").GetValue(fc);
            foreach (var (side, socket) in new[] { ("L", leftSocket), ("R", rightSocket) })
            foreach (var (source, target) in new[] { ("__sps_depth_meters", "Depth"), ("__sps_plug_radius_meters", "PlugRadius") })
            {
                var e = System.Activator.CreateInstance(ipT, true);
                F(ipT, "sourceObject").SetValue(e, socket);
                F(ipT, "sourceParam").SetValue(e, source);
                F(ipT, "targetParam").SetValue(e, $"{FingerWrapRig.ModuleName}/{side}/{target}");
                inject.Add(e);
            }
            F(furyT, "content").SetValue(fury, fc);
            EditorUtility.SetDirty(fury);
        }

        static string FirstLines(string s, int n) => string.Join("\n", s.Split('\n').Take(n));
    }
}
