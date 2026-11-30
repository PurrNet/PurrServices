using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NUnit.Framework;
using PurrNet;
using PurrNet.Services.Capture;
using PurrNet.Services.Editor.Capture;
using UnityEditor;
using UnityEngine;
#if PURRSERVICES_ANIMATION
using UnityEditor.Animations;
#endif
using Object = UnityEngine.Object;

public class RigDescriberTests
{
    const string Folder = "Assets/__PurrCaptureRigTest";

    readonly List<Object> _made = new List<Object>();

    [TearDown]
    public void TearDown()
    {
        foreach (var o in _made)
        {
            if (o)
                Object.DestroyImmediate(o);
        }
        _made.Clear();
        if (AssetDatabase.IsValidFolder(Folder))
            AssetDatabase.DeleteAsset(Folder);
    }

    Transform Make(string name, Transform parent, Vector3 position)
    {
        var go = new GameObject(name);
        if (parent)
            go.transform.SetParent(parent, false);
        else
            _made.Add(go);
        go.transform.localPosition = position;
        return go.transform;
    }

    static SkinnedMeshRenderer Skin(Transform at, params Transform[] bones)
    {
        var skin = at.gameObject.AddComponent<SkinnedMeshRenderer>();
        skin.bones = bones;
        return skin;
    }

    [Test]
    public void BonesFollowRendererOrderThenExtraBones()
    {
        var root = Make("Root", null, Vector3.zero);
        var hips = Make("Hips", root, new Vector3(0, 1, 0));
        var spine = Make("Spine", hips, new Vector3(0, 0.25f, 0));
        var holder = Make("Holder", spine, Vector3.zero);
        var head = Make("Head", holder, new Vector3(0, 0.5f, 0));
        var legL = Make("LegL", hips, new Vector3(-0.2f, 0, 0));
        var prop = Make("Prop", root, new Vector3(1, 0, 0));
        var body = Make("Body", root, Vector3.zero);
        var hat = Make("Hat", root, Vector3.zero);
        var outside = Make("Outside", null, Vector3.zero);

        // Renderers in hierarchy order: Body before Hat. Duplicates keep their first index.
        Skin(body, spine, hips, legL);
        Skin(hat, head, hips);
        var bones = root.gameObject.AddComponent<NetworkBones>();
        bones.extraBones = new[] { null, prop, spine, outside };

        var order = RigDescriber.GatherBones(bones);
        CollectionAssert.AreEqual(new[] { spine, hips, legL, head, prop, outside }, order);

        var json = (Dictionary<string, object>)Json.Parse(RigDescriber.Bones(bones));
        Assert.AreEqual(6.0, json["count"]);
        var list = (List<object>)json["list"];
        Assert.AreEqual(6, list.Count);

        var names = new List<string>();
        var parents = new List<double>();
        var paths = new List<string>();
        foreach (Dictionary<string, object> bone in list)
        {
            names.Add((string)bone["n"]);
            parents.Add((double)bone["parent"]);
            paths.Add((string)bone["p"]);
        }
        CollectionAssert.AreEqual(new[] { "Spine", "Hips", "LegL", "Head", "Prop", "Outside" }, names);
        // Head's parent is Holder, which is not a bone: the nearest bone above it is Spine (index 0).
        CollectionAssert.AreEqual(new[] { 1.0, -1, 1, 0, -1, -1 }, parents);
        CollectionAssert.AreEqual(new[] { "Hips/Spine", "Hips", "Hips/LegL", "Hips/Spine/Holder/Head", "Prop", null }, paths);

        var t = (List<object>)((Dictionary<string, object>)list[0])["t"];
        Assert.AreEqual(10, t.Count);
        Assert.AreEqual(0.25, (double)t[1], 1e-6);
        Assert.AreEqual(1.0, (double)t[6], 1e-6);

        var skins = (List<object>)json["skins"];
        Assert.AreEqual(2, skins.Count);
        Assert.AreEqual("Body", ((Dictionary<string, object>)skins[0])["p"]);
        Assert.AreEqual(3.0, ((Dictionary<string, object>)skins[0])["n"]);
    }

    [Test]
    public void RelativePathGoesUpWhenNeeded()
    {
        var root = Make("Root", null, Vector3.zero);
        var a = Make("A", root, Vector3.zero);
        var b = Make("B", a, Vector3.zero);
        var c = Make("C", root, Vector3.zero);
        Assert.AreEqual("", RigDescriber.RelativePath(a, a));
        Assert.AreEqual("B", RigDescriber.RelativePath(a, b));
        Assert.AreEqual("../C", RigDescriber.RelativePath(a, c));
        Assert.AreEqual("../../C", RigDescriber.RelativePath(b, c));
    }

    [Test]
    public void SceneDescriberWritesBonesOnTheComponent()
    {
        var root = Make("Player", null, Vector3.zero);
        var hips = Make("Hips", root, Vector3.up);
        Skin(Make("Mesh", root, Vector3.zero), hips);
        root.gameObject.AddComponent<NetworkBones>();

        var describer = new SceneDescriber();
        var json = new PartJson();
        describer.Describe(json, root.gameObject, describer.OrderOf(root.gameObject), true);
        var node = (Dictionary<string, object>)Json.Parse(json.ToString());
        var component = (Dictionary<string, object>)((List<object>)node["c"])[0];
        var bones = (Dictionary<string, object>)component["bones"];
        Assert.AreEqual(1.0, bones["count"]);
        Assert.AreEqual("Hips", ((Dictionary<string, object>)((List<object>)bones["list"])[0])["n"]);
    }

#if PURRSERVICES_ANIMATION
    AnimatorController MakeController()
    {
        AssetDatabase.CreateFolder("Assets", "__PurrCaptureRigTest");
        var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Test.controller");
        controller.AddParameter("Speed", AnimatorControllerParameterType.Float);
        controller.AddParameter("Mode", AnimatorControllerParameterType.Int);
        controller.AddParameter("Grounded", AnimatorControllerParameterType.Bool);
        controller.AddParameter("Jump", AnimatorControllerParameterType.Trigger);
        var parameters = controller.parameters;
        parameters[0].defaultFloat = 0.5f;
        parameters[2].defaultBool = true;
        controller.parameters = parameters;

        var machine = controller.layers[0].stateMachine;
        var idle = machine.AddState("Idle");
        var run = machine.AddState("Run");
        run.tag = "Moving";
        var sub = machine.AddStateMachine("Air");
        var fall = sub.AddState("Fall");
        machine.defaultState = idle;
        var toRun = idle.AddTransition(run);
        toRun.AddCondition(AnimatorConditionMode.Greater, 0.1f, "Speed");
        toRun.hasExitTime = false;
        machine.AddAnyStateTransition(fall).AddCondition(AnimatorConditionMode.If, 0, "Jump");

        controller.AddLayer("Upper");
        var layers = controller.layers;
        layers[1].defaultWeight = 0.75f;
        controller.layers = layers;
        controller.layers[1].stateMachine.AddState("Wave");
        AssetDatabase.SaveAssets();
        return controller;
    }

    static Dictionary<string, object> Find(List<object> list, string name)
    {
        foreach (Dictionary<string, object> entry in list)
        {
            if ((string)entry["n"] == name)
                return entry;
        }
        return null;
    }

    [Test]
    public void ControllerNamesParametersLayersAndStates()
    {
        var controller = MakeController();
        var json = (Dictionary<string, object>)Json.Parse(RigDescriber.Controller(controller));

        var parameters = (List<object>)json["parameters"];
        Assert.AreEqual(4, parameters.Count);
        var expected = new[] { ("Speed", "float"), ("Mode", "int"), ("Grounded", "bool"), ("Jump", "trigger") };
        for (int i = 0; i < expected.Length; i++)
        {
            var p = (Dictionary<string, object>)parameters[i];
            Assert.AreEqual(expected[i].Item1, p["n"]);
            Assert.AreEqual(expected[i].Item2, p["type"]);
            Assert.AreEqual((double)Animator.StringToHash(expected[i].Item1), p["h"]);
        }
        Assert.AreEqual(0.5, ((Dictionary<string, object>)parameters[0])["d"]);
        Assert.AreEqual(true, ((Dictionary<string, object>)parameters[2])["d"]);

        var layers = (List<object>)json["layers"];
        Assert.AreEqual(2, layers.Count);
        var baseLayer = (Dictionary<string, object>)layers[0];
        var upper = (Dictionary<string, object>)layers[1];
        Assert.AreEqual("Base Layer", baseLayer["n"]);
        Assert.AreEqual(1.0, baseLayer["w"]);
        Assert.AreEqual(0.75, upper["w"]);

        var states = (List<object>)baseLayer["states"];
        var idle = Find(states, "Idle");
        var run = Find(states, "Run");
        var fall = Find(states, "Fall");
        Assert.AreEqual(true, idle["default"]);
        Assert.AreEqual((double)Animator.StringToHash("Base Layer.Idle"), idle["h"]);
        Assert.AreEqual((double)Animator.StringToHash("Idle"), idle["s"]);
        Assert.AreEqual("Base Layer.Air.Fall", fall["path"]);
        Assert.AreEqual((double)Animator.StringToHash("Base Layer.Air.Fall"), fall["h"]);
        Assert.AreEqual("Moving", run["tag"]);
        Assert.AreEqual((double)Animator.StringToHash("Moving"), run["tagH"]);

        var transition = (Dictionary<string, object>)((List<object>)idle["tr"])[0];
        Assert.AreEqual((double)states.IndexOf(run), transition["to"]);
        var condition = (List<object>)((List<object>)transition["c"])[0];
        Assert.AreEqual("Greater", condition[0]);
        Assert.AreEqual("Speed", condition[1]);
        Assert.AreEqual(0.1, (double)condition[2], 1e-6);
        var any = (Dictionary<string, object>)((List<object>)baseLayer["any"])[0];
        Assert.AreEqual((double)states.IndexOf(fall), any["to"]);

        Assert.IsNotNull(Find((List<object>)upper["states"], "Wave"));
        Assert.AreEqual("Base Layer.Air", ((Dictionary<string, object>)((List<object>)baseLayer["machines"])[0])["path"]);
    }

    [Test]
    public void FullPathHashesMatchTheRunningAnimator()
    {
        var controller = MakeController();
        var go = Make("Animated", null, Vector3.zero).gameObject;
        var animator = go.AddComponent<Animator>();
        animator.runtimeAnimatorController = controller;
        animator.Update(0f);

        var json = (Dictionary<string, object>)Json.Parse(RigDescriber.Controller(controller));
        var layers = (List<object>)json["layers"];
        for (int l = 0; l < 2; l++)
        {
            var info = animator.GetCurrentAnimatorStateInfo(l);
            var states = (List<object>)((Dictionary<string, object>)layers[l])["states"];
            bool found = false;
            foreach (Dictionary<string, object> state in states)
            {
                if ((double)state["h"] == info.fullPathHash)
                {
                    found = true;
                    Assert.AreEqual((double)info.shortNameHash, state["s"]);
                }
            }
            Assert.IsTrue(found, "layer " + l + " state " + info.fullPathHash + " not described");
        }

        // NetworkAnimator's parameter indices count Animator.parameters at runtime.
        var runtimeParameters = animator.parameters;
        var described = (List<object>)json["parameters"];
        Assert.AreEqual(runtimeParameters.Length, described.Count);
        for (int i = 0; i < runtimeParameters.Length; i++)
            Assert.AreEqual((double)runtimeParameters[i].nameHash, ((Dictionary<string, object>)described[i])["h"]);
    }

    [Test]
    public void NetworkAnimatorNamesItsControllerThroughOverrides()
    {
        var controller = MakeController();
        var over = new AnimatorOverrideController(controller);
        AssetDatabase.CreateAsset(over, Folder + "/Test.overrideController");

        var root = Make("Player", null, Vector3.zero);
        var model = Make("Model", root, Vector3.zero);
        var animator = model.gameObject.AddComponent<Animator>();
        animator.runtimeAnimatorController = over;
        var network = root.gameObject.AddComponent<NetworkAnimator>();
        using (var serialized = new SerializedObject(network))
        {
            serialized.FindProperty("_animator").objectReferenceValue = animator;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        var describer = new SceneDescriber();
        var json = new PartJson().BeginObject().Key("root");
        describer.Describe(json, root.gameObject, describer.OrderOf(root.gameObject), true);
        describer.WriteControllers(json);
        json.EndObject();
        var parsed = (Dictionary<string, object>)Json.Parse(json.ToString());

        string key = RigDescriber.AssetKey(controller);
        var component = (Dictionary<string, object>)((List<object>)((Dictionary<string, object>)parsed["root"])["c"])[0];
        var described = (Dictionary<string, object>)component["animator"];
        Assert.AreEqual("Model", described["p"]);
        Assert.AreEqual(key, described["controller"]);
        Assert.AreEqual(RigDescriber.AssetKey(over), ((List<object>)described["override"])[0]);

        var controllers = (Dictionary<string, object>)parsed["animatorControllers"];
        Assert.AreEqual(1, controllers.Count);
        Assert.AreEqual("Test", ((Dictionary<string, object>)controllers[key])["name"]);
        Assert.AreEqual(0, describer.controllers.Count, "written controllers are forgotten");
    }
#endif

    /// <summary>Minimal JSON reader for the assertions: objects, arrays, strings, numbers (double), booleans, null.</summary>
    static class Json
    {
        public static object Parse(string text)
        {
            int at = 0;
            var value = Value(text, ref at);
            Skip(text, ref at);
            Assert.AreEqual(text.Length, at, "trailing JSON");
            return value;
        }

        static void Skip(string s, ref int at)
        {
            while (at < s.Length && char.IsWhiteSpace(s[at]))
                at++;
        }

        static object Value(string s, ref int at)
        {
            Skip(s, ref at);
            char c = s[at];
            if (c == '{')
            {
                var map = new Dictionary<string, object>();
                at++;
                Skip(s, ref at);
                if (s[at] == '}')
                {
                    at++;
                    return map;
                }
                while (true)
                {
                    Skip(s, ref at);
                    string key = String(s, ref at);
                    Skip(s, ref at);
                    Assert.AreEqual(':', s[at++]);
                    map[key] = Value(s, ref at);
                    Skip(s, ref at);
                    if (s[at++] == '}')
                        return map;
                }
            }
            if (c == '[')
            {
                var list = new List<object>();
                at++;
                Skip(s, ref at);
                if (s[at] == ']')
                {
                    at++;
                    return list;
                }
                while (true)
                {
                    list.Add(Value(s, ref at));
                    Skip(s, ref at);
                    if (s[at++] == ']')
                        return list;
                }
            }
            if (c == '"')
                return String(s, ref at);
            if (s.Substring(at).StartsWith("true", StringComparison.Ordinal))
            {
                at += 4;
                return true;
            }
            if (s.Substring(at).StartsWith("false", StringComparison.Ordinal))
            {
                at += 5;
                return false;
            }
            if (s.Substring(at).StartsWith("null", StringComparison.Ordinal))
            {
                at += 4;
                return null;
            }
            int start = at;
            while (at < s.Length && "+-0123456789.eE".IndexOf(s[at]) >= 0)
                at++;
            return double.Parse(s.Substring(start, at - start), CultureInfo.InvariantCulture);
        }

        static string String(string s, ref int at)
        {
            Assert.AreEqual('"', s[at++]);
            var text = new StringBuilder();
            while (s[at] != '"')
            {
                if (s[at] == '\\')
                {
                    at++;
                    char e = s[at++];
                    switch (e)
                    {
                        case 'n': text.Append('\n'); break;
                        case 't': text.Append('\t'); break;
                        case 'r': text.Append('\r'); break;
                        case 'b': text.Append('\b'); break;
                        case 'f': text.Append('\f'); break;
                        case 'u':
                            text.Append((char)Convert.ToInt32(s.Substring(at, 4), 16));
                            at += 4;
                            break;
                        default: text.Append(e); break;
                    }
                }
                else
                    text.Append(s[at++]);
            }
            at++;
            return text.ToString();
        }
    }
}
