using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;

namespace ZoeyAddons.FingerWrap
{
    /// <summary>
    /// Builds the FingerWrap rig and its FX controller.
    ///
    /// Rig: per finger bone, a local-space VRCRotationConstraint whose source 0 is the bone itself (the live
    /// tracked/gesture pose) and whose sources 1..N are pose nodes holding the bone's local rotation for the
    /// finger chain wrapped around a plug of radius radii[k]. The wrap is solved against the SPS hand socket:
    /// the plug centreline runs along the socket's +Z, pushed off the socket point by its own radius along the
    /// socket's +Y when the socket uses SPS "Radius Offset". Per hand, one receiver on the socket axis reports
    /// which end of the ring the plug comes from (its base's local Z).
    ///
    /// Controller: each finger reads the plug as a capsule. Its own cross-section of the plug follows from where
    /// the finger sits along the socket axis, the tip's depth and the plug radius: a finger on the shaft wraps the
    /// shaft, a finger over the rounded tip closes onto the tip's smaller cross-section, a finger just past the
    /// tip closes around the end, and fingers further past it stay on tracking.
    ///
    /// FingerWrapInstaller (Tools > FingerWrap) drives this and wires the FullController.
    /// Re-running rebuilds the L/R subtrees in place and leaves the module root alone.
    /// </summary>
    public static class FingerWrapRig
    {
        public const string ModuleName = "FingerWrap";
        public static readonly float[] DefaultRadii = { 0.003f, 0.006f, 0.012f, 0.02f, 0.03f, 0.045f };

        // Feel constants (metres along the socket axis, measured from the plug tip toward the empty side):
        // a finger stays closed over the end of the plug up to CapHold past the tip, and is back on tracking
        // at Release past it.
        const float CapHold = 0.012f;
        const float Release = 0.04f;
        // The plug base must sit inside the sensor for its side to read; plug senders are sized to the plug length.
        const float SenseRadius = 0.15f;

        static readonly string[] Fingers = { "Thumb", "Index", "Middle", "Ring", "Little" };
        static readonly string[] Segments = { "Proximal", "Intermediate", "Distal" };

        static readonly string[] ThumbMuscles = { "Thumb 1 Stretched", "Thumb Spread", "Thumb 2 Stretched", "Thumb 3 Stretched" };
        // A tucked thumb is kept for a radius only if no sampled point of it sinks deeper than this (metres).
        const float ThumbTuckTolerance = 0.0015f;
        // Where the tuck does not fit, the thumb surface solve is pushed to run around the plug rather than along
        // it: cost per unit of (segment direction · plug axis)², against the squared contact error in metres.
        const float ThumbWrapBias = 2e-5f;
        // Joint limits in degrees, positive = toward the plug. The thumb base also swings tangentially (ψ):
        // the plug surface meets the thenar, so the thumb needs room to turn around the shaft.
        static readonly Vector2[] FingerPhi = { new(-15, 90), new(0, 105), new(0, 80) };
        static readonly Vector2[] ThumbPhi = { new(-45, 60), new(-10, 60), new(-10, 80) };
        static readonly Vector2 ThumbPsi = new(-60, 60);

        public static string PoseNodeName(float radius) => "r" + Mathf.RoundToInt(radius * 1000f).ToString("D2");
        public static string HostName(string finger, string segment) => finger + " " + segment;

        class Chain
        {
            public string finger;
            public Transform[] bones = new Transform[3];
            public float[] halfThickness = new float[3];
            public Vector3[] restDirLocal = new Vector3[3]; // bone axis in its own local frame (unit)
            public float[] length = new float[3];           // joint-to-joint, distal = joint-to-tip-pad (hand units)
            public float axial;                             // metres along the socket +Z from the socket point
            public Quaternion[][] solved;                   // [radius][segment] local rotations
            public Vector3[][] joints;                      // [radius] hand-local base, knuckles and tip pad
            public string[] notes;
        }

        /// <summary>A hand socket's effective entrance frame (its transform plus the VRCFury socket's own offset).</summary>
        public struct SocketFrame
        {
            public GameObject owner;     // the GameObject carrying the SPS socket (the FullController injection source)
            public Vector3 position;     // world
            public Quaternion rotation;  // world; +Z outward along the ring axis, +Y the radius-offset side
            public bool radiusOffset;    // SPS "Radius Offset": the plug surface, not its centreline, meets the socket point

            /// <summary>Reads a VRCFury SPS socket component on <paramref name="socket"/>; null when there is none.</summary>
            public static SocketFrame? From(Transform socket)
            {
                if (socket == null) return null;
                var comp = socket.GetComponents<MonoBehaviour>().FirstOrDefault(c => c != null && c.GetType().FullName == SocketTypeName);
                if (comp == null) return null;
                var t = comp.GetType();
                var pos = (Vector3)t.GetField("position").GetValue(comp);
                var rot = (Vector3)t.GetField("rotation").GetValue(comp);
                return new SocketFrame
                {
                    owner = socket.gameObject,
                    position = socket.TransformPoint(pos),
                    rotation = socket.rotation * Quaternion.Euler(rot),
                    radiusOffset = (bool)t.GetField("useRadiusOffset").GetValue(comp)
                };
            }
        }

        public const string SocketTypeName = "VF.Component.VRCFuryHapticSocket";

        public static string Build(GameObject avatarRoot, SocketFrame leftSocket, SocketFrame rightSocket, string controllerPath, float[] radii = null)
        {
            radii ??= DefaultRadii;
            var log = new StringBuilder();
            var animator = avatarRoot.GetComponent<Animator>();
            if (animator == null || animator.avatar == null || !animator.avatar.isHuman)
                return "FAIL: " + avatarRoot.name + " has no humanoid Animator";

            var boneMap = ResolveHumanBones(avatarRoot, animator);
            var module = avatarRoot.transform.Find(ModuleName);
            if (module == null)
            {
                module = new GameObject(ModuleName).transform;
                module.SetParent(avatarRoot.transform, false);
            }

            var thickness = MeasureHalfThickness(avatarRoot, boneMap);
            var sides = new Dictionary<string, List<Chain>>();

            foreach (var (side, socket) in new[] { ("Left", leftSocket), ("Right", rightSocket) })
            {
                var hand = boneMap[side + "Hand"];
                var chains = new List<Chain>();
                foreach (var finger in Fingers)
                {
                    var ch = new Chain { finger = finger };
                    for (int s = 0; s < 3; s++)
                    {
                        var key = side + finger + Segments[s];
                        if (!boneMap.TryGetValue(key, out var t)) return "FAIL: humanoid bone " + key + " unmapped";
                        ch.bones[s] = t;
                    }
                    var tipLen = thickness.TryGetValue(ch.bones[2], out var dm) ? dm.tipLength : 0f;
                    for (int s = 0; s < 3; s++)
                    {
                        var b = ch.bones[s];
                        ch.halfThickness[s] = thickness.TryGetValue(b, out var m) && m.half > 0 ? m.half : 0.008f;
                        Vector3 axisWorld;
                        float len;
                        if (s < 2)
                        {
                            var next = ch.bones[s + 1];
                            axisWorld = next.position - b.position;
                            len = hand.InverseTransformVector(axisWorld).magnitude;
                        }
                        else
                        {
                            axisWorld = b.position - ch.bones[1].position;
                            len = tipLen > 0 ? tipLen / hand.lossyScale.x : hand.InverseTransformVector(axisWorld).magnitude * 0.85f;
                        }
                        ch.restDirLocal[s] = b.InverseTransformDirection(axisWorld).normalized;
                        ch.length[s] = len;
                    }
                    chains.Add(ch);
                }

                var C0 = hand.InverseTransformPoint(socket.position);
                var up = hand.InverseTransformDirection(socket.rotation * Vector3.up).normalized;
                var axis = hand.InverseTransformDirection(socket.rotation * Vector3.forward).normalized;
                var offsetDir = socket.radiusOffset ? up : Vector3.zero;
                float handScale = hand.lossyScale.x;
                log.AppendLine($"[{side}] socket handLocal={C0:F4} up={up:F3} axis={axis:F3}");

                foreach (var ch in chains)
                {
                    // Where the finger sits along the plug: mean of its three joints and tip pad at rest.
                    var pts = ch.bones.Select(b => hand.InverseTransformPoint(b.position)).ToList();
                    pts.Add(pts[2] + hand.InverseTransformDirection(ch.bones[2].TransformDirection(ch.restDirLocal[2])).normalized * ch.length[2]);
                    ch.axial = pts.Average(p => Vector3.Dot(p - C0, axis)) * handScale;

                    ch.solved = new Quaternion[radii.Length][];
                    ch.joints = new Vector3[radii.Length][];
                    ch.notes = new string[radii.Length];
                    for (int k = 0; k < radii.Length; k++)
                    {
                        float r = radii[k] / handScale;
                        ch.solved[k] = SolveChain(hand, ch, C0 + offsetDir * r, axis, r, handScale, out ch.joints[k], out ch.notes[k]);
                    }
                }

                // Thumb over the fingers where it fits: a humanoid-muscle search tucks the thumb pad onto the
                // wrapped index finger. It is kept per radius only where the thumb clears the plug and the index
                // finger; elsewhere the surface solve above stands (thumb laid along the shaft).
                var thumb = chains.First(c => c.finger == "Thumb");
                var index = chains.First(c => c.finger == "Index");
                var snapshot = avatarRoot.GetComponentsInChildren<Transform>(true)
                    .Select(t => (t, t.localPosition, t.localRotation, t.localScale)).ToList();
                var hph = new HumanPoseHandler(animator.avatar, avatarRoot.transform);
                try
                {
                    var muscleIdx = ThumbMuscles.Select(m => System.Array.IndexOf(HumanTrait.MuscleName, side + " " + m)).ToArray();
                    if (muscleIdx.Any(i => i < 0)) return "FAIL: thumb muscle names not found";
                    var basePose = new HumanPose();
                    hph.GetHumanPose(ref basePose);
                    for (int k = 0; k < radii.Length; k++)
                    {
                        float r = radii[k] / handScale;
                        var tucked = SolveThumbTuck(hph, basePose, muscleIdx, hand, thumb, index, k, C0 + offsetDir * r, axis, r, handScale, out var worstPen, out var tuckNote);
                        if (worstPen * handScale < ThumbTuckTolerance)
                        {
                            thumb.solved[k] = tucked;
                            thumb.notes[k] = "tucked " + tuckNote;
                        }
                        else thumb.notes[k] += " (tuck rejected: " + tuckNote + ")";
                    }
                }
                finally
                {
                    hph.Dispose();
                    foreach (var (t, p, q, s) in snapshot) { t.localPosition = p; t.localRotation = q; t.localScale = s; }
                }

                // Rebuild this side's subtree.
                var sideName = side == "Left" ? "L" : "R";
                var old = module.Find(sideName);
                if (old != null) Object.DestroyImmediate(old.gameObject);
                var sideRoot = new GameObject(sideName).transform;
                sideRoot.SetParent(module, false);

                foreach (var ch in chains)
                {
                    for (int s = 0; s < 3; s++)
                    {
                        var bone = ch.bones[s];
                        var host = new GameObject(HostName(ch.finger, Segments[s])).transform;
                        host.SetParent(sideRoot, false);
                        var con = host.gameObject.AddComponent<VRCRotationConstraint>();
                        con.TargetTransform = bone;
                        con.SolveInLocalSpace = true;
                        con.GlobalWeight = 1f;
                        con.RotationOffset = Vector3.zero;
                        con.RotationAtRest = bone.localEulerAngles;
                        con.AffectsRotationX = con.AffectsRotationY = con.AffectsRotationZ = true;
                        con.AddSource(new VRCConstraintSource { SourceTransform = bone, Weight = 1f });
                        for (int k = 0; k < radii.Length; k++)
                        {
                            var node = new GameObject(PoseNodeName(radii[k])).transform;
                            node.SetParent(host, false);
                            node.localRotation = ch.solved[k][s];
                            con.AddSource(new VRCConstraintSource { SourceTransform = node, Weight = 0f });
                        }
                        con.Locked = true;
                        con.IsActive = true;
                    }
                    log.AppendLine($"  {ch.finger,-6} axial={ch.axial * 1000:F1}mm h=[{string.Join(",", ch.halfThickness.Select(h => (h * 1000).ToString("F1")))}]mm " +
                                   $"len=[{string.Join(",", ch.length.Select(l => (l * handScale * 1000).ToString("F1")))}]mm");
                    for (int k = 0; k < radii.Length; k++)
                        log.AppendLine($"    {PoseNodeName(radii[k])}: {ch.notes[k]}");
                }

                // Direction sensor: sits on the socket point in the socket's frame, riding the hand bone; its
                // sender-local Z is positive when the plug base is on the socket's +Z side.
                var sense = new GameObject("Plug Side").AddComponent<VRCContactReceiver>();
                sense.transform.SetParent(sideRoot, false);
                sense.rootTransform = hand;
                sense.position = C0;
                sense.rotation = Quaternion.Inverse(hand.rotation) * socket.rotation;
                sense.shapeType = ContactBase.ShapeType.Sphere;
                sense.radius = SenseRadius / handScale;
                sense.receiverType = ContactReceiver.ReceiverType.Constant;
                sense.allowSelf = true;
                sense.allowOthers = true;
                sense.localOnly = false;
                sense.collisionTags = new List<string>
                {
                    "SPS/Plug/_public", "SPS/Plug/hand", "SPS/Plug/hand" + side.ToLowerInvariant(), "SPS/Plug/nothips",
                    "TPS_Pen_Penetrating"
                };
                sense.parameter = $"{ModuleName}/{sideName}/Plug";
                sense.advancedParameters = ContactReceiver.AdvancedParameter.SenderLocalPosition;

                sides[sideName] = chains;
            }

            BuildController(sides, radii, controllerPath);
            return "OK\n" + log;
        }

        /// <summary>
        /// Writes the FX controller: one Direct tree; per finger, 1D on the plug side → 1D on plug radius → 1D on tip
        /// depth, whose stops place that finger's cross-section of a capsule plug onto the pose nodes.
        /// Inputs, injected by the VRCFury FullController from the hand sockets (metres, self + others):
        /// Depth = tip distance outside the socket point (negative = inside), PlugRadius = the plug's average radius;
        /// Plug_SenderLocalPositionZ comes from the module's own receiver (which end of the ring the plug enters).
        /// Per finger, u = (finger's position along the socket axis from the plug's entry end) - Depth: u >= R wraps
        /// the shaft, 0..R follows the rounded tip, 0..-CapHold stays closed around the end, -Release is tracking.
        /// </summary>
        static void BuildController(Dictionary<string, List<Chain>> sides, float[] radii, string path)
        {
            AssetDatabase.DeleteAsset(path);
            var ctrl = AnimatorController.CreateAnimatorControllerAtPath(path);
            string one = ModuleName + "/One";
            ctrl.parameters = new AnimatorControllerParameter[0];
            void Param(string n, float def) => ctrl.AddParameter(new AnimatorControllerParameter { name = n, type = AnimatorControllerParameterType.Float, defaultFloat = def });
            Param(one, 1);
            foreach (var s in sides.Keys)
            {
                Param($"{ModuleName}/{s}/Depth", 100);
                Param($"{ModuleName}/{s}/PlugRadius", 0);
                Param($"{ModuleName}/{s}/Plug_SenderLocalPositionZ", 0);
            }

            T Sub<T>(T o) where T : Object { o.hideFlags = HideFlags.HideInHierarchy; AssetDatabase.AddObjectToAsset(o, ctrl); return o; }
            BlendTree Tree(string name, string param) => Sub(new BlendTree { name = name, blendType = BlendTreeType.Simple1D, blendParameter = param, useAutomaticThresholds = false });

            var clips = new Dictionary<string, AnimationClip>();
            AnimationClip Clip(string side, Chain ch, int pose)
            {
                var name = $"{side}_{ch.finger}_" + (pose == 0 ? "Open" : PoseNodeName(radii[pose - 1]));
                if (clips.TryGetValue(name, out var c)) return c;
                c = Sub(new AnimationClip { name = name });
                for (int seg = 0; seg < 3; seg++)
                    for (int src = 0; src <= radii.Length; src++)
                        AnimationUtility.SetEditorCurve(c,
                            EditorCurveBinding.FloatCurve($"{side}/{HostName(ch.finger, Segments[seg])}", typeof(VRCRotationConstraint), $"Sources.source{src}.Weight"),
                            AnimationCurve.Constant(0, 1f / 60f, src == pose ? 1 : 0));
                return clips[name] = c;
            }

            var root = Sub(new BlendTree { name = "FingerWrap", blendType = BlendTreeType.Direct });
            var rootChildren = new List<ChildMotion>();
            foreach (var (s, chains) in sides)
            foreach (var ch in chains)
            {
                var sideTree = Tree($"{s} {ch.finger}", $"{ModuleName}/{s}/Plug_SenderLocalPositionZ");
                foreach (var (label, sign, at) in new[] { ("from -Z", -1f, -0.01f), ("from +Z", 1f, 0.01f) })
                {
                    float a = sign * ch.axial;
                    var radiusTree = Tree($"{s} {ch.finger} {label}", $"{ModuleName}/{s}/PlugRadius");
                    for (int k = 0; k < radii.Length; k++)
                    {
                        float R = radii[k];
                        // (u, pose index: 0 = Open, k+1 = radii[k])
                        var stops = new List<(float u, int pose)> { (R, k + 1) };
                        for (int j = 1; j < k; j++) // poses strictly between the end cap and the shaft
                            stops.Add((R - Mathf.Sqrt(R * R - radii[j] * radii[j]), j + 1));
                        stops.Add((0f, 1));
                        stops.Add((-CapHold, 1));
                        stops.Add((-Release, 0));
                        var depthTree = Tree($"{s} {ch.finger} {label} R{Mathf.RoundToInt(R * 1000)}", $"{ModuleName}/{s}/Depth");
                        foreach (var (u, pose) in stops.OrderBy(t => a - t.u)) depthTree.AddChild(Clip(s, ch, pose), a - u);
                        radiusTree.AddChild(depthTree, R);
                    }
                    sideTree.AddChild(radiusTree, at);
                }
                rootChildren.Add(new ChildMotion { motion = sideTree, directBlendParameter = one, timeScale = 1 });
            }
            root.children = rootChildren.ToArray();

            var layer = ctrl.layers[0];
            layer.name = "FingerWrap";
            layer.defaultWeight = 1;
            var state = layer.stateMachine.AddState("Wrap");
            state.motion = root;
            state.writeDefaultValues = true;
            layer.stateMachine.defaultState = state;
            ctrl.layers = new[] { layer };
            EditorUtility.SetDirty(ctrl);
            AssetDatabase.SaveAssets();
        }

        /// <summary>
        /// Greedy proximal→distal wrap: each segment turns about the axis that swings its far end toward the
        /// plug centreline until that end sits on the plug surface (radius + measured half-thickness), within
        /// joint limits, never letting the segment sink into the plug. Returns per-segment local rotations.
        /// </summary>
        static Quaternion[] SolveChain(Transform hand, Chain ch, Vector3 C, Vector3 axis, float r, float handScale, out Vector3[] joints, out string note)
        {
            var handRot = hand.rotation;
            bool thumb = ch.finger == "Thumb";
            var limits = thumb ? ThumbPhi : FingerPhi;

            // Hand-local state of the chain at rest.
            var parentRot = Quaternion.Inverse(handRot) * ch.bones[0].parent.rotation;
            var P0 = hand.InverseTransformPoint(ch.bones[0].position);
            var local = ch.bones.Select(b => b.localRotation).ToArray();
            var result = new Quaternion[3];
            var sb = new StringBuilder();

            float Dist(Vector3 p)
            {
                var v = p - C;
                return (v - Vector3.Dot(v, axis) * axis).magnitude;
            }

            Vector3 pos = P0;
            Quaternion parent = parentRot;
            joints = new Vector3[4];
            joints[0] = P0;
            for (int s = 0; s < 3; s++)
            {
                float rho = r + ch.halfThickness[s] / handScale;
                var hq = parent * local[s];
                var dir = hq * ch.restDirLocal[s];
                var radial = pos - C;
                radial -= Vector3.Dot(radial, axis) * axis;
                var radialN = radial.sqrMagnitude > 1e-10f ? radial.normalized : Vector3.Cross(axis, dir).normalized;
                var flex = Vector3.Cross(dir, radialN);
                if (flex.sqrMagnitude < 1e-8f) flex = axis;
                flex.Normalize();
                // +φ must bring the far end toward the centreline.
                var probe = Quaternion.AngleAxis(5f, flex) * dir;
                if (Dist(pos + probe * ch.length[s]) > Dist(pos + dir * ch.length[s])) flex = -flex;

                var phiRange = limits[s];
                var psiRange = thumb && s == 0 ? ThumbPsi : Vector2.zero;
                float best = float.MaxValue, bestPhi = 0, bestPsi = 0;
                for (float psi = psiRange.x; psi <= psiRange.y + 1e-3f; psi += 2f)
                for (float phi = phiRange.x; phi <= phiRange.y + 1e-3f; phi += 1f)
                {
                    var rot = Quaternion.AngleAxis(phi, flex) * Quaternion.AngleAxis(psi, radialN);
                    var d = rot * dir;
                    var end = pos + d * ch.length[s];
                    float gap = Dist(end) - rho;
                    float cost = gap * gap;
                    for (int i = 1; i <= 4; i++)
                    {
                        float pen = rho - Dist(pos + d * (ch.length[s] * i / 4f));
                        if (pen > 0) cost += 10f * pen * pen;
                    }
                    float pr = phi * Mathf.Deg2Rad, sr = psi * Mathf.Deg2Rad;
                    cost += 2e-6f * (pr * pr + sr * sr);
                    if (thumb) { float ax = Vector3.Dot(d, axis); cost += ThumbWrapBias * ax * ax; }
                    if (cost < best) { best = cost; bestPhi = phi; bestPsi = psi; }
                }

                var R = Quaternion.AngleAxis(bestPhi, flex) * Quaternion.AngleAxis(bestPsi, radialN);
                var newHq = R * hq;
                result[s] = Quaternion.Inverse(parent) * newHq;
                var newDir = newHq * ch.restDirLocal[s];
                var endPos = pos + newDir * ch.length[s];
                float endGap = (Dist(endPos) - rho) * handScale * 1000f;
                sb.Append($"{Segments[s][0]} φ{bestPhi:F0}{(psiRange != Vector2.zero ? " ψ" + bestPsi.ToString("F0") : "")} gap{endGap:F1}mm  ");

                parent = newHq;
                pos = endPos;
                joints[s + 1] = endPos;
            }
            note = sb.ToString();
            return result;
        }

        /// <summary>
        /// Thumb tuck: search the four humanoid thumb muscles (coarse grid, then two refinements) for the pose whose
        /// tip pad rests on top of the wrapped index finger's middle phalanx, without the thumb's outer two segments
        /// sinking into the plug or the index finger. The thumb base may meet the plug (the thenar sits on it).
        /// Leaves the rig wherever the last pose put it; the caller restores.
        /// </summary>
        static Quaternion[] SolveThumbTuck(HumanPoseHandler hph, HumanPose basePose, int[] muscleIdx, Transform hand, Chain th, Chain index,
            int k, Vector3 C, Vector3 axis, float r, float handScale, out float worstPen, out string note)
        {
            var ij = index.joints[k];
            float Dist(Vector3 p) { var v = p - C; return (v - Vector3.Dot(v, axis) * axis).magnitude; }
            Vector3 Radial(Vector3 p) { var v = p - C; v -= Vector3.Dot(v, axis) * axis; return v.normalized; }
            float SegDist(Vector3 p, Vector3 a, Vector3 b)
            {
                var ab = b - a; float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / Mathf.Max(ab.sqrMagnitude, 1e-12f));
                return (a + ab * t - p).magnitude;
            }
            var mid = (ij[1] + ij[2]) * 0.5f;
            var target = mid + Radial(mid) * ((index.halfThickness[1] + th.halfThickness[2]) / handScale);
            float idxHalf = index.halfThickness.Average() / handScale;
            var samples = new (int seg, float t)[] { (0, 0.75f), (0, 1f), (1, 0.33f), (1, 0.66f), (1, 1f), (2, 0.5f), (2, 1f) };

            var pose = basePose;
            pose.muscles = (float[])basePose.muscles.Clone();
            var penSeg = new float[3];
            float Cost(float[] m, out float tipErr, out float pen)
            {
                for (int i = 0; i < 4; i++) pose.muscles[muscleIdx[i]] = m[i];
                hph.SetHumanPose(ref pose);
                var j = new Vector3[4];
                for (int b = 0; b < 3; b++) j[b] = hand.InverseTransformPoint(th.bones[b].position);
                j[3] = j[2] + hand.InverseTransformDirection(th.bones[2].TransformDirection(th.restDirLocal[2])).normalized * th.length[2];
                tipErr = (j[3] - target).magnitude;
                float cost = tipErr * tipErr;
                pen = 0;
                penSeg[0] = penSeg[1] = penSeg[2] = 0;
                foreach (var (seg, t) in samples)
                {
                    var p = Vector3.Lerp(j[seg], j[seg + 1], t);
                    float d = r + th.halfThickness[seg] / handScale - Dist(p);
                    if (seg > 0)
                    {
                        float clear = th.halfThickness[seg] / handScale + idxHalf;
                        for (int s = 0; s < 3; s++) d = Mathf.Max(d, clear - SegDist(p, ij[s], ij[s + 1]));
                    }
                    if (d > 0) { cost += 10f * d * d; pen = Mathf.Max(pen, d); penSeg[seg] = Mathf.Max(penSeg[seg], d); }
                }
                foreach (var v in m) cost += 2e-6f * v * v;
                return cost;
            }

            var best = new float[4];
            float bestCost = Cost(best, out _, out _);
            foreach (var (step, span) in new[] { (1f / 3f, 3), (0.1f, 2), (0.04f, 2) })
            {
                var center = (float[])best.Clone();
                var m = new float[4];
                for (int a = -span; a <= span; a++)
                for (int b = -span; b <= span; b++)
                for (int c = -span; c <= span; c++)
                for (int d = -span; d <= span; d++)
                {
                    m[0] = Mathf.Clamp(center[0] + a * step, -1, 1);
                    m[1] = Mathf.Clamp(center[1] + b * step, -1, 1);
                    m[2] = Mathf.Clamp(center[2] + c * step, -1, 1);
                    m[3] = Mathf.Clamp(center[3] + d * step, -1, 1);
                    float cst = Cost(m, out _, out _);
                    if (cst < bestCost) { bestCost = cst; best = (float[])m.Clone(); }
                }
            }
            Cost(best, out var err, out worstPen);
            note = $"muscles[{string.Join(",", best.Select(v => v.ToString("F2")))}] tipToIndex{err * handScale * 1000f:F1}mm pen{worstPen * handScale * 1000f:F1}mm " +
                   $"(P/I/D {string.Join("/", penSeg.Select(v => (v * handScale * 1000f).ToString("F1")))})";
            return th.bones.Select(b => b.localRotation).ToArray();
        }

        struct Measure { public float half; public float tipLength; }

        /// <summary>Median radial distance of each finger bone's dominantly-weighted skin vertices from the bone
        /// axis (half-thickness, metres), and for distal bones the distance to the fingertip pad centre.</summary>
        static Dictionary<Transform, Measure> MeasureHalfThickness(GameObject avatarRoot, Dictionary<string, Transform> boneMap)
        {
            var fingerBones = new HashSet<Transform>(boneMap.Where(kv => Fingers.Any(f => kv.Key.Contains(f))).Select(kv => kv.Value));
            var radial = new Dictionary<Transform, List<float>>();
            var axial = new Dictionary<Transform, List<float>>();
            foreach (var smr in avatarRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr.sharedMesh == null || !smr.gameObject.activeInHierarchy) continue;
                var bones = smr.bones;
                if (!bones.Any(b => b != null && fingerBones.Contains(b))) continue;
                var baked = new Mesh();
                smr.BakeMesh(baked, true);
                var verts = baked.vertices;
                var weights = smr.sharedMesh.boneWeights;
                // BakeMesh(useScale: true) bakes the transform's scale in, so map back without it.
                var l2w = Matrix4x4.TRS(smr.transform.position, smr.transform.rotation, Vector3.one);
                for (int i = 0; i < verts.Length && i < weights.Length; i++)
                {
                    var w = weights[i];
                    if (w.weight0 < 0.6f || w.boneIndex0 >= bones.Length) continue;
                    var b = bones[w.boneIndex0];
                    if (b == null || !fingerBones.Contains(b)) continue;
                    var p = b.InverseTransformPoint(l2w.MultiplyPoint3x4(verts[i]));
                    Vector3 dir = Vector3.up;
                    if (b.childCount > 0) dir = b.GetChild(0).localPosition.normalized;
                    else if (b.parent != null) dir = b.InverseTransformDirection(b.position - b.parent.position).normalized;
                    float y = Vector3.Dot(p, dir);
                    float rad = (p - y * dir).magnitude * b.lossyScale.x;
                    if (!radial.TryGetValue(b, out var lr)) { radial[b] = lr = new List<float>(); axial[b] = new List<float>(); }
                    lr.Add(rad);
                    axial[b].Add(y * b.lossyScale.x);
                }
                Object.DestroyImmediate(baked);
            }
            var result = new Dictionary<Transform, Measure>();
            foreach (var kv in radial)
            {
                var rs = kv.Value.OrderBy(x => x).ToList();
                float half = rs[rs.Count / 2];
                var ys = axial[kv.Key].OrderBy(x => x).ToList();
                float tip = ys[(int)(ys.Count * 0.97f)] - half;
                result[kv.Key] = new Measure { half = half, tipLength = Mathf.Max(tip, 0f) };
            }
            return result;
        }

        static Dictionary<string, Transform> ResolveHumanBones(GameObject avatarRoot, Animator animator)
        {
            var map = new Dictionary<string, Transform>();
            var byName = new Dictionary<string, Transform>();
            foreach (var t in avatarRoot.GetComponentsInChildren<Transform>(true))
                if (!byName.ContainsKey(t.name)) byName[t.name] = t;
            var human = animator.avatar.humanDescription.human;
            foreach (HumanBodyBones hb in System.Enum.GetValues(typeof(HumanBodyBones)))
            {
                if (hb == HumanBodyBones.LastBone) continue;
                var t = animator.GetBoneTransform(hb);
                if (t == null)
                {
                    var humanName = HumanTrait.BoneName[(int)hb];
                    var hbEntry = human.FirstOrDefault(h => h.humanName == humanName);
                    if (!string.IsNullOrEmpty(hbEntry.boneName)) byName.TryGetValue(hbEntry.boneName, out t);
                }
                if (t != null) map[hb.ToString()] = t;
            }
            return map;
        }
    }
}
