using System;
using System.Collections.Generic;
using System.Text;
using PurrNet.Services.Capture;
using UnityEditor;
using UnityEngine;
#if PURRSERVICES_ANIMATION
using UnityEditor.Animations;
#endif

namespace PurrNet.Services.Editor.Capture
{
    internal static class RigDescriber
    {
        public const int MaxBones = 4096;
        public const int MaxStates = 4096;

        static double Round(float value, double scale = 10000) => Math.Round(value * scale) / scale;

        public static List<Transform> GatherBones(NetworkBones bones, List<(Transform renderer, int count)> skins = null)
        {
            var list = new List<Transform>();
            foreach (var renderer in bones.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var rendererBones = renderer.bones;
                skins?.Add((renderer.transform, rendererBones.Length));
                for (int i = 0; i < rendererBones.Length; i++)
                {
                    if (!list.Contains(rendererBones[i]))
                        list.Add(rendererBones[i]);
                }
            }

            var extra = bones.extraBones;
            if (extra != null)
            {
                for (int i = 0; i < extra.Length; i++)
                {
                    var bone = extra[i];
                    if (!bone)
                        continue;
                    if (!list.Contains(bone))
                        list.Add(bone);
                }
            }
            return list;
        }

        public static string RelativePath(Transform from, Transform to)
        {
            if (!from || !to)
                return null;
            var up = new List<Transform>();
            for (var t = from; t; t = t.parent)
                up.Add(t);
            var down = new List<string>();
            var at = to;
            int common = -1;
            while (at)
            {
                common = up.IndexOf(at);
                if (common >= 0)
                    break;
                down.Add(at.name);
                at = at.parent;
            }
            if (common < 0)
                return null;
            var path = new StringBuilder();
            for (int i = 0; i < common; i++)
            {
                if (path.Length > 0)
                    path.Append('/');
                path.Append("..");
            }
            for (int i = down.Count - 1; i >= 0; i--)
            {
                if (path.Length > 0)
                    path.Append('/');
                path.Append(down[i]);
            }
            return path.ToString();
        }

        public static string Bones(NetworkBones component)
        {
            var skins = new List<(Transform renderer, int count)>();
            var bones = GatherBones(component, skins);
            var own = component.transform;

            var json = new PartJson().BeginObject().Prop("count", bones.Count);
            json.Key("skins").BeginArray();
            foreach (var (renderer, count) in skins)
                json.BeginObject().Prop("p", RelativePath(own, renderer)).Prop("n", count).EndObject();
            json.EndArray();

            var index = new Dictionary<Transform, int>();
            for (int i = 0; i < bones.Count; i++)
            {
                if (bones[i] && !index.ContainsKey(bones[i]))
                    index[bones[i]] = i;
            }

            json.Key("list").BeginArray();
            int written = Math.Min(bones.Count, MaxBones);
            for (int i = 0; i < written; i++)
            {
                var bone = bones[i];
                if (!bone)
                {
                    json.BeginObject().Prop("n", null).Prop("missing", true).EndObject();
                    continue;
                }
                int parent = -1;
                for (var t = bone.parent; t; t = t.parent)
                {
                    if (index.TryGetValue(t, out parent))
                        break;
                    parent = -1;
                }
                var p = bone.localPosition;
                var r = bone.localRotation;
                var s = bone.localScale;
                json.BeginObject().Prop("n", bone.name).Prop("p", RelativePath(own, bone)).Prop("parent", parent)
                    .Key("t").BeginArray()
                    .Value(Round(p.x)).Value(Round(p.y)).Value(Round(p.z))
                    .Value(Round(r.x, 100000)).Value(Round(r.y, 100000)).Value(Round(r.z, 100000)).Value(Round(r.w, 100000))
                    .Value(Round(s.x)).Value(Round(s.y)).Value(Round(s.z))
                    .EndArray().EndObject();
            }
            json.EndArray();
            if (written < bones.Count)
                json.Prop("truncated", true);
            return json.EndObject().ToString();
        }

        public static string AssetKey(UnityEngine.Object asset)
        {
            if (!asset || !EditorUtility.IsPersistent(asset))
                return null;
            return AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long fileId)
                ? guid + ":" + fileId
                : null;
        }

#if PURRSERVICES_ANIMATION
        public static string Animator(NetworkAnimator component, IDictionary<string, string> controllers)
        {
            var animator = component.animator;
            var json = new PartJson().BeginObject();
            if (!animator)
                return json.Prop("none", true).EndObject().ToString();
            json.Prop("p", RelativePath(component.transform, animator.transform));
            if (!animator.enabled)
                json.Prop("disabled", true);

            using (var serialized = new SerializedObject(animator))
            {
                // By reference only: loading the avatar would load the model file it lives in, meshes included.
                var avatar = serialized.FindProperty("m_Avatar");
#if UNITY_6000_4_OR_NEWER
                // 6000.4 added objectReferenceEntityIdValue; newer editors make the InstanceID API a compile error.
                if (avatar != null && avatar.objectReferenceEntityIdValue != EntityId.None &&
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(avatar.objectReferenceEntityIdValue, out string g, out long f))
                    json.Prop("avatar", g + ":" + f);
#else
#pragma warning disable CS0618 // obsolete in 6000.2-6000.3, which have no EntityId property yet
                if (avatar != null && avatar.objectReferenceInstanceIDValue != 0 &&
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(avatar.objectReferenceInstanceIDValue, out string g, out long f))
                    json.Prop("avatar", g + ":" + f);
#pragma warning restore CS0618
#endif
            }

            var runtime = animator.runtimeAnimatorController;
            var overrides = new List<string>();
            var controller = Resolve(runtime, overrides);
            if (overrides.Count > 0)
            {
                json.Key("override").BeginArray();
                foreach (var key in overrides)
                    json.Value(key);
                json.EndArray();
            }
            string controllerKey = AssetKey(controller);
            if (controller)
            {
                json.Prop("controller", controllerKey);
                if (controllerKey != null && controllers != null && !controllers.ContainsKey(controllerKey))
                    controllers[controllerKey] = Controller(controller);
            }
            else if (runtime)
                json.Prop("controllerType", runtime.GetType().FullName);
            return json.EndObject().ToString();
        }

        /// <summary>Follows AnimatorOverrideControllers down to the AnimatorController they override.</summary>
        public static AnimatorController Resolve(RuntimeAnimatorController runtime, List<string> overrides = null)
        {
            for (int depth = 0; runtime && depth < 16; depth++)
            {
                if (runtime is AnimatorController controller)
                    return controller;
                if (!(runtime is AnimatorOverrideController over))
                    return null;
                overrides?.Add(AssetKey(over));
                runtime = over.runtimeAnimatorController;
            }
            return null;
        }

        static string ParameterType(AnimatorControllerParameterType type) => type switch
        {
            AnimatorControllerParameterType.Float => "float",
            AnimatorControllerParameterType.Int => "int",
            AnimatorControllerParameterType.Bool => "bool",
            AnimatorControllerParameterType.Trigger => "trigger",
            _ => type.ToString()
        };

        sealed class LayerStates
        {
            public readonly List<(AnimatorState state, string path)> states = new List<(AnimatorState, string)>();
            public readonly Dictionary<AnimatorState, int> index = new Dictionary<AnimatorState, int>();
            public readonly List<(AnimatorStateMachine machine, string path)> machines = new List<(AnimatorStateMachine, string)>();
        }

        static void Collect(AnimatorStateMachine machine, string path, LayerStates into, int depth)
        {
            if (!machine || depth > 32)
                return;
            into.machines.Add((machine, path));
            foreach (var child in machine.states)
            {
                if (!child.state || into.index.ContainsKey(child.state) || into.states.Count >= MaxStates)
                    continue;
                into.index[child.state] = into.states.Count;
                into.states.Add((child.state, path + "." + child.state.name));
            }
            foreach (var sub in machine.stateMachines)
                Collect(sub.stateMachine, path + "." + sub.stateMachine.name, into, depth + 1);
        }

        /// <summary>
        /// A controller's description. Parameter order is the order of Animator.parameters at runtime, which is what
        /// NetworkAnimator's parameter indices count. Hashes are Animator.StringToHash values (signed int32).
        /// Motions are not read, so no clip is loaded.
        /// </summary>
        public static string Controller(AnimatorController controller)
        {
            var json = new PartJson().BeginObject().Prop("name", controller.name);

            json.Key("parameters").BeginArray();
            foreach (var parameter in controller.parameters)
            {
                json.BeginObject().Prop("n", parameter.name).Prop("type", ParameterType(parameter.type))
                    .Prop("h", parameter.nameHash);
                switch (parameter.type)
                {
                    case AnimatorControllerParameterType.Float:
                        json.Prop("d", Round(parameter.defaultFloat, 1000000));
                        break;
                    case AnimatorControllerParameterType.Int:
                        json.Prop("d", parameter.defaultInt);
                        break;
                    case AnimatorControllerParameterType.Bool:
                    case AnimatorControllerParameterType.Trigger:
                        json.Prop("d", parameter.defaultBool);
                        break;
                }
                json.EndObject();
            }
            json.EndArray();

            var layers = controller.layers;
            json.Key("layers").BeginArray();
            for (int l = 0; l < layers.Length; l++)
            {
                var layer = layers[l];
                // A synced layer plays the states of another layer under its own name.
                var machine = layer.syncedLayerIndex >= 0 && layer.syncedLayerIndex < layers.Length
                    ? layers[layer.syncedLayerIndex].stateMachine
                    : layer.stateMachine;
                json.BeginObject().Prop("n", layer.name).Prop("h", UnityEngine.Animator.StringToHash(layer.name))
                    .Prop("w", l == 0 ? 1 : Round(layer.defaultWeight, 1000000))
                    .Prop("blending", layer.blendingMode == AnimatorLayerBlendingMode.Additive ? "additive" : "override");
                if (layer.syncedLayerIndex >= 0)
                    json.Prop("synced", layer.syncedLayerIndex);
                if (layer.iKPass)
                    json.Prop("ik", true);

                var states = new LayerStates();
                Collect(machine, layer.name, states, 0);

                if (states.machines.Count > 1)
                {
                    json.Key("machines").BeginArray();
                    for (int m = 1; m < states.machines.Count; m++)
                    {
                        var path = states.machines[m].path;
                        json.BeginObject().Prop("path", path).Prop("h", UnityEngine.Animator.StringToHash(path)).EndObject();
                    }
                    json.EndArray();
                }

                var defaultState = machine ? machine.defaultState : null;
                json.Key("states").BeginArray();
                foreach (var (state, path) in states.states)
                {
                    json.BeginObject().Prop("n", state.name).Prop("path", path)
                        .Prop("h", UnityEngine.Animator.StringToHash(path)).Prop("s", state.nameHash);
                    if (!string.IsNullOrEmpty(state.tag))
                        json.Prop("tag", state.tag).Prop("tagH", UnityEngine.Animator.StringToHash(state.tag));
                    if (state == defaultState)
                        json.Prop("default", true);
                    if (!Mathf.Approximately(state.speed, 1f))
                        json.Prop("speed", Round(state.speed, 1000000));
                    if (state.speedParameterActive && !string.IsNullOrEmpty(state.speedParameter))
                        json.Prop("speedParam", state.speedParameter);
                    if (state.writeDefaultValues == false)
                        json.Prop("noWriteDefaults", true);
                    Transitions(json, state.transitions, states);
                    json.EndObject();
                }
                json.EndArray();

                // Any State transitions of every state machine in the layer.
                bool anyOpen = false;
                foreach (var (sub, _) in states.machines)
                {
                    if (!sub || sub.anyStateTransitions.Length == 0)
                        continue;
                    if (!anyOpen)
                    {
                        anyOpen = true;
                        json.Key("any").BeginArray();
                    }
                    foreach (var transition in sub.anyStateTransitions)
                        Transition(json, transition, states);
                }
                if (anyOpen)
                    json.EndArray();

                json.EndObject();
            }
            json.EndArray();
            return json.EndObject().ToString();
        }

        static void Transitions(PartJson json, AnimatorStateTransition[] transitions, LayerStates states)
        {
            if (transitions == null || transitions.Length == 0)
                return;
            json.Key("tr").BeginArray();
            foreach (var transition in transitions)
                Transition(json, transition, states);
            json.EndArray();
        }

        // to = state index in this layer's list; exit = goes to Exit; machine = path of a target state machine.
        static void Transition(PartJson json, AnimatorStateTransition transition, LayerStates states)
        {
            if (!transition)
                return;
            json.BeginObject();
            if (transition.destinationState && states.index.TryGetValue(transition.destinationState, out int to))
                json.Prop("to", to);
            else if (transition.destinationStateMachine)
            {
                string path = null;
                foreach (var (machine, machinePath) in states.machines)
                {
                    if (machine == transition.destinationStateMachine)
                        path = machinePath;
                }
                json.Prop("machine", path);
            }
            else if (transition.isExit)
                json.Prop("exit", true);
            if (transition.hasExitTime)
                json.Prop("exitTime", Round(transition.exitTime, 1000000));
            json.Prop("dur", Round(transition.duration, 1000000));
            if (!transition.hasFixedDuration)
                json.Prop("normalized", true);
            if (transition.offset != 0)
                json.Prop("offset", Round(transition.offset, 1000000));
            if (transition.mute)
                json.Prop("mute", true);
            if (transition.solo)
                json.Prop("solo", true);
            var conditions = transition.conditions;
            if (conditions.Length > 0)
            {
                json.Key("c").BeginArray();
                foreach (var condition in conditions)
                {
                    json.BeginArray().Value(condition.mode.ToString()).Value(condition.parameter)
                        .Value(Round(condition.threshold, 1000000)).EndArray();
                }
                json.EndArray();
            }
            json.EndObject();
        }
#endif
    }
}
