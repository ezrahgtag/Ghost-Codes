using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using UnityEngine;

namespace GhostHopper
{
    [BepInPlugin("com.you.ghosthopper", "Ghost Hopper", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        private readonly string[] codes =
        {
            // Most popular first
            "PBBV", "DAISY09", "J3VU", "GHOST", "RUN", "DAISY", "BANSHEE", "SPIDER", "BEES"
        };

        private float held;
        private bool waitForRelease;
        private bool broken;
        private bool on = true;
        private bool hidden;
        private Coroutine search;
        private float offHeld;
        private bool offWait;
        private bool sticks, leftStick, rightStick;
        private object wrist, wristText;
        private bool wristBroken;
        private object handBone, forearmBone;
        private int alongArm, lift; // centimetres, changed with the buttons on the PC panel

        private void Move(int along, int up)
        {
            alongArm += along;
            lift += up;
            PlayerPrefs.SetInt("GhostHopperAlong", alongArm);
            PlayerPrefs.SetInt("GhostHopperLift", lift);
        }
        private string wristPlace = "not ready";
        private float offShown;

        // ---------- Joysticks ----------
        private static bool Try(Func<bool> read) { try { return read(); } catch { return false; } }

        // Down means clicked in or pulled toward you. Tries every way the game reads it.
        private static bool StickDown(object input, string side)
        {
            string hand = side.ToLower();
            return Try(() => SteamClicked(side))                                              // Steam, click
                || Try(() => Pulled(Get(SteamAction(side + "Joystick2DAxis"), "axis")))       // Steam, pull
                || Try(() => Pulled(Get(input, hand + "ControllerPrimary2DAxis")))            // Meta, pull
                || Try(() => MetaClicked(input, hand));                                       // Meta, click
        }

        private static bool Pulled(object stick) { return (float)Get(stick, "y") < -0.7f; }

        private static object SteamAction(string name)
        {
            return FindType("Valve.VR.SteamVR_Actions").GetProperty("gorillaTag_" + name).GetValue(null, null);
        }

        private static bool SteamClicked(string side)
        {
            object action = SteamAction(side + "JoystickClick");
            Type source = FindType("Valve.VR.SteamVR_Input_Sources");
            MethodInfo state = action.GetType().GetMethod("GetState", new[] { source });
            return (bool)state.Invoke(action, new[] { Enum.Parse(source, "Any") });
        }

        private static bool MetaClicked(object input, string hand)
        {
            object device = Get(input, hand + "ControllerDevice");
            object usage = FindType("UnityEngine.XR.CommonUsages").GetField("primary2DAxisClick").GetValue(null);
            foreach (MethodInfo m in device.GetType().GetMethods())
            {
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name != "TryGetFeatureValue" || ps.Length != 2 || ps[0].ParameterType != usage.GetType()) continue;
                object[] args = { usage, null };
                return (bool)m.Invoke(device, args) && (bool)args[1];
            }
            return false;
        }

        private static readonly Dictionary<string, Type> types = new Dictionary<string, Type>();

        private static Type FindType(string name)
        {
            Type found;
            if (types.TryGetValue(name, out found)) return found;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                found = a.GetType(name);
                if (found != null) { types[name] = found; return found; }
            }
            return null;
        }

        // ---------- Stick setup: learn which inputs your controllers really send ----------
        private readonly List<string> learned = new List<string>();
        private readonly Dictionary<string, float> seen = new Dictionary<string, float>();
        private readonly List<string> resting = new List<string>();
        private int setup;       // 0 = off, 1 = let go, 2 = hold
        private float setupTime;

        private void StartSetup()
        {
            if (search != null) StopSearch("Stopped.");
            setup = 1;
            setupTime = 3f;
            resting.Clear();
            seen.Clear();
        }

        private static bool Wanted(string name)
        {
            string n = name.ToLower();
            return !(n.Contains("grip") || n.Contains("grab") || n.Contains("trigger")
                  || n.Contains("index") || n.Contains("touch"));
        }

        // Reads buttons and sticks from every place the game can. Keys start with L| or R|.
        private static Dictionary<string, bool> ReadInputs(object input, List<string> only)
        {
            Dictionary<string, bool> now = new Dictionary<string, bool>();
            Func<string, bool> want = k => only == null ? Wanted(k) : only.Contains(k);
            string[] sides = { "Left", "Right" };

            Try(() => // SteamVR actions
            {
                Type source = FindType("Valve.VR.SteamVR_Input_Sources");
                foreach (PropertyInfo p in FindType("Valve.VR.SteamVR_Actions")
                             .GetProperties(BindingFlags.Public | BindingFlags.Static))
                    foreach (string side in sides)
                    {
                        string key = side.Substring(0, 1) + "|steam:" + p.Name;
                        if (!want(key)) continue;
                        Try(() =>
                        {
                            object action = p.GetValue(null, null);
                            object hand = Enum.Parse(source, side + "Hand");
                            MethodInfo button = action.GetType().GetMethod("GetState", new[] { source });
                            MethodInfo axis = action.GetType().GetMethod("GetAxis", new[] { source });
                            if (button != null && button.ReturnType == typeof(bool))
                                now[key] = (bool)button.Invoke(action, new[] { hand })
                                    || (p.Name.Contains(side) && (bool)button.Invoke(action, new[] { Enum.Parse(source, "Any") }));
                            else if (axis != null && axis.ReturnType.Name == "Vector2")
                                now[key] = Pulled(axis.Invoke(action, new[] { hand }));
                            return true;
                        });
                    }
                return true;
            });

            Try(() => // the game's own input fields
            {
                foreach (FieldInfo f in input.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    string lower = f.Name.ToLower();
                    if (!lower.StartsWith("left") && !lower.StartsWith("right")) continue;
                    string key = (lower.StartsWith("left") ? "L|" : "R|") + "game:" + f.Name;
                    if (!want(key)) continue;
                    if (f.FieldType == typeof(bool)) now[key] = (bool)f.GetValue(input);
                    else if (f.FieldType.Name == "Vector2") now[key] = Pulled(f.GetValue(input));
                }
                return true;
            });

            foreach (string side in sides) // Unity XR devices
                Try(() =>
                {
                    MethodInfo get = FindType("UnityEngine.XR.InputDevices").GetMethod("GetDeviceAtXRNode");
                    object device = get.Invoke(null, new[] {
                        Enum.ToObject(get.GetParameters()[0].ParameterType, side == "Left" ? 4 : 5) });
                    Type usages = FindType("UnityEngine.XR.CommonUsages");
                    foreach (string usage in new[] { "primary2DAxisClick", "secondary2DAxisClick", "primaryButton",
                                                     "secondaryButton", "primary2DAxis", "secondary2DAxis" })
                    {
                        string key = side.Substring(0, 1) + "|xr:" + usage;
                        if (!want(key)) continue;
                        Try(() =>
                        {
                            object wanted = usages.GetField(usage).GetValue(null);
                            foreach (MethodInfo m in device.GetType().GetMethods())
                            {
                                ParameterInfo[] ps = m.GetParameters();
                                if (m.Name != "TryGetFeatureValue" || ps.Length != 2
                                    || ps[0].ParameterType != wanted.GetType()) continue;
                                object[] args = { wanted, null };
                                if ((bool)m.Invoke(device, args))
                                    now[key] = args[1] is bool ? (bool)args[1] : Pulled(args[1]);
                            }
                            return true;
                        });
                    }
                    return true;
                });
            return now;
        }

        private bool LearnedDown(Dictionary<string, bool> now, string side)
        {
            foreach (var pair in now)
                if (pair.Value && pair.Key.StartsWith(side)) return true;
            return false;
        }

        private void RunSetup(object input)
        {
            setupTime -= Time.deltaTime;
            int left = (int)Math.Ceiling(setupTime);
            Dictionary<string, bool> now = ReadInputs(input, null);
            if (setup == 1)
            {
                Say("Let go of both sticks... " + left, "#FFD75E");
                foreach (var pair in now)
                    if (pair.Value && !resting.Contains(pair.Key)) resting.Add(pair.Key);
                if (setupTime <= 0f) { setup = 2; setupTime = 5f; Buzz(); }
                return;
            }

            Say("Now hold BOTH sticks down! " + left, "#5CFF9A");
            foreach (var pair in now)
            {
                if (!pair.Value || resting.Contains(pair.Key)) continue;
                float time;
                seen.TryGetValue(pair.Key, out time);
                seen[pair.Key] = time + Time.deltaTime;
            }
            if (setupTime > 0f) return;

            setup = 0;
            offWait = true;
            bool gotLeft = false, gotRight = false;
            List<string> found = new List<string>();
            foreach (var pair in seen)
            {
                if (pair.Value < 1f) continue;
                found.Add(pair.Key);
                if (pair.Key.StartsWith("L|")) gotLeft = true;
                else gotRight = true;
            }
            Logger.LogInfo("Stick setup saw: " + string.Join(", ", found.ToArray()));
            if (gotLeft && gotRight)
            {
                learned.Clear();
                learned.AddRange(found);
                PlayerPrefs.SetString("GhostHopperSticks", string.Join(";", found.ToArray()));
                Say("Sticks saved! Hold them to turn off.", "#5CFF9A");
            }
            else
            {
                string which = gotLeft ? "Only saw the left one." : gotRight ? "Only saw the right one." : "Saw nothing.";
                Say(which + " Set up again, holding X + A instead.", "#FF9F5C");
            }
            Buzz(0.5f);
        }

        // ---------- Tiny screen on your left wrist ----------
        private void LateUpdate()
        {
            if (wristBroken) return;
            try { Wrist(); }
            catch (Exception e)
            {
                wristBroken = true;
                Logger.LogError("Ghost Hopper wrist screen failed: " + e);
                Say("Wrist screen error: " + e.GetBaseException().Message, "#FF9F5C");
            }
        }

        private void Wrist()
        {
            object tagger = Singleton("GorillaTagger");
            object camera;
            TryRead(FindType("UnityEngine.Camera"), null, "main", out camera);
            if (tagger == null || camera == null) return;
            object hand = Get(tagger, "leftHandTransform");

            if (offShown > 0f) offShown -= Time.deltaTime;
            bool show = on || offShown > 0f;
            if (wrist == null || wrist.Equals(null))
            {
                if (!show) return;
                BuildWrist();
            }
            wrist.GetType().GetMethod("SetActive").Invoke(wrist, new object[] { show });
            if (!show) return;

            // Find the wrist joint on your gorilla's left arm
            object spot = Get(hand, "position");
            float x = (float)Get(spot, "x"), y = (float)Get(spot, "y"), z = (float)Get(spot, "z");
            wristPlace = "by hand";
            Try(() =>
            {
                if (handBone == null || handBone.Equals(null) || forearmBone == null || forearmBone.Equals(null))
                {
                    object skin = Get(Get(tagger, "offlineVRRig"), "mainSkin");
                    foreach (object bone in (Array)Get(skin, "bones"))
                    {
                        string name = (string)Get(bone, "name");
                        if (name == "hand.L") handBone = bone;
                        if (name == "forearm.L") forearmBone = bone;
                    }
                }
                object h = Get(handBone, "position"), f = Get(forearmBone, "position");
                float hx = (float)Get(h, "x"), hy = (float)Get(h, "y"), hz = (float)Get(h, "z");
                float dx = (float)Get(f, "x") - hx, dy = (float)Get(f, "y") - hy, dz = (float)Get(f, "z") - hz;
                float length = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                // Ignore the arm if it is nowhere near your real hand
                float gap = Math.Abs(hx - x) + Math.Abs(hy - y) + Math.Abs(hz - z);
                if (length < 0.001f || gap > 0.8f) return false;
                x = hx + dx / length * alongArm / 100f;
                y = hy + dy / length * alongArm / 100f;
                z = hz + dz / length * alongArm / 100f;
                wristPlace = "on wrist";
                return true;
            });

            // Lift it off the arm, toward your eyes
            object eyePos = Get(Get(camera, "transform"), "position");
            float ex = (float)Get(eyePos, "x"), ey = (float)Get(eyePos, "y"), ez = (float)Get(eyePos, "z");
            float far = (float)Math.Sqrt((ex - x) * (ex - x) + (ey - y) * (ey - y) + (ez - z) * (ez - z));
            if (far > 0.1f)
            {
                x += (ex - x) / far * lift / 100f;
                y += (ey - y) / far * lift / 100f;
                z += (ez - z) / far * lift / 100f;
            }
            object away = Vector3(x - ex, y - ey, z - ez);
            object transform = Get(wrist, "transform");
            Set(transform, "position", Vector3(x, y, z));
            Set(transform, "rotation", FindType("UnityEngine.Quaternion")
                .GetMethod("LookRotation", new[] { away.GetType() }).Invoke(null, new[] { away }));

            Set(wristText, "text", !on ? "<b><color=#FF5C63>GHOST HOPPER OFF</color></b>"
                : "<b><color=#C9A8FF>GHOST HOPPER</color></b>\n<color=" + color + ">" + status
                  + "</color>\nRoom: " + room + "\n<size=70%><color=#8E8EA0>Hold both sticks = off</color></size>");
        }

        private void BuildWrist()
        {
            Type go = FindType("UnityEngine.GameObject");
            Type unityObject = FindType("UnityEngine.Object");
            Type textType = FindType("TMPro.TextMeshPro");
            // Borrow a font the game already shows in VR
            object sample = unityObject.GetMethod("FindObjectOfType", new[] { typeof(Type) })
                .Invoke(null, new object[] { textType });

            object root = Activator.CreateInstance(go, new object[] { "GhostHopperWrist" });
            object rootTransform = Get(root, "transform");

            // Dark background
            object back = go.GetMethod("CreatePrimitive")
                .Invoke(null, new[] { Enum.ToObject(FindType("UnityEngine.PrimitiveType"), 3) }); // cube
            object solid = Component(back, "GetComponent", FindType("UnityEngine.Collider"));
            Set(solid, "enabled", false); // so your hand can't bump into it
            unityObject.GetMethod("Destroy", new[] { unityObject }).Invoke(null, new[] { solid });
            object paint = Get(Component(back, "GetComponent", FindType("UnityEngine.MeshRenderer")), "material");
            object shader = FindType("UnityEngine.Shader").GetMethod("Find", new[] { typeof(string) })
                .Invoke(null, new object[] { "GUI/Text Shader" });
            if (shader != null) Set(paint, "shader", shader);
            Set(paint, "color", new Color(0.05f, 0.05f, 0.09f, 0.92f));
            object backTransform = Get(back, "transform");
            Parent(backTransform, rootTransform);
            Set(backTransform, "localScale", Vector3(0.115f, 0.07f, 0.001f));
            Set(backTransform, "localPosition", Vector3(0f, 0f, 0f));

            // Text
            object label = Activator.CreateInstance(go, new object[] { "GhostHopperText" });
            wristText = Component(label, "AddComponent", textType);
            if (sample != null) Set(wristText, "font", Get(sample, "font"));
            Set(wristText, "fontSize", 0.085f);
            PropertyInfo align = wristText.GetType().GetProperty("alignment");
            align.SetValue(wristText, Enum.Parse(align.PropertyType, "Center"), null);
            object textTransform = Get(label, "transform");
            Set(textTransform, "sizeDelta", Activator.CreateInstance(FindType("UnityEngine.Vector2"), 0.11f, 0.066f));
            Parent(textTransform, rootTransform);
            Set(textTransform, "localPosition", Vector3(0f, 0f, -0.004f));
            wrist = root;
        }

        private static object Component(object gameObject, string method, Type kind)
        {
            return gameObject.GetType().GetMethod(method, new[] { typeof(Type) }).Invoke(gameObject, new object[] { kind });
        }

        private static void Parent(object child, object parent)
        {
            Type transform = FindType("UnityEngine.Transform");
            transform.GetMethod("SetParent", new[] { transform, typeof(bool) }).Invoke(child, new object[] { parent, false });
        }

        private static object Vector3(float x, float y, float z)
        {
            return Activator.CreateInstance(FindType("UnityEngine.Vector3"), x, y, z);
        }

        private static void Set(object target, string name, object value)
        {
            target.GetType().GetProperty(name).SetValue(target, value, null);
        }

        // ---------- Joining ----------
        public class Answer
        {
            public string result;
            public void Take<T>(T value) { result = value.ToString(); }
        }

        // Asks the game to join, and gets told right away if the room is full
        private Answer Join(string code)
        {
            Answer answer = new Answer();
            object controller = Singleton("GorillaNetworking.PhotonNetworkController");
            MethodInfo join = controller.GetType().GetMethod("AttemptToJoinSpecificRoomAsync");
            if (join == null || join.GetParameters().Length != 3)
            {
                Call(controller, "AttemptToJoinSpecificRoom", code);
                return answer;
            }
            ParameterInfo[] ps = join.GetParameters();
            Delegate reply = Delegate.CreateDelegate(ps[2].ParameterType, answer,
                typeof(Answer).GetMethod("Take").MakeGenericMethod(ps[2].ParameterType.GetGenericArguments()));
            join.Invoke(controller, new object[] { code, Enum.Parse(ps[1].ParameterType, "Solo"), reply });
            return answer;
        }

        private string status = "Waiting for the game...";
        private string color = "#FFFFFF";
        private string room = "none";
        private bool leftGrip, rightGrip, leftTrigger, rightTrigger;

        private void Say(string text, string hex) { status = text; color = hex; }

        // ---------- Look ----------
        private static readonly string[] themeNames = { "RGB", "Purple", "Ocean", "Blood", "Toxic", "Gold" };
        private static readonly Color[] accents =
        {
            new Color(1f, 1f, 1f, 1f),       // not used, RGB is a rainbow
            new Color(0.68f, 0.52f, 1f, 1f),
            new Color(0.35f, 0.76f, 1f, 1f),
            new Color(1f, 0.4f, 0.44f, 1f),
            new Color(0.45f, 0.92f, 0.5f, 1f),
            new Color(1f, 0.8f, 0.35f, 1f)
        };
        private static int theme;
        private static GUIStyle left, center, right;
        private static MethodInfo rounded;

        private void Awake()
        {
            theme = PlayerPrefs.GetInt("GhostHopperTheme", 0);
            alongArm = PlayerPrefs.GetInt("GhostHopperAlong", 4);
            lift = PlayerPrefs.GetInt("GhostHopperLift", 6);
            foreach (string key in PlayerPrefs.GetString("GhostHopperSticks", "").Split(';'))
                if (key.Length > 0) learned.Add(key);
            if (theme < 0 || theme >= themeNames.Length) theme = 0;
            foreach (MethodInfo m in typeof(GUI).GetMethods())
            {
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "DrawTexture" && ps.Length == 8 && ps[6].ParameterType == typeof(float))
                    rounded = m;
            }
        }

        private static Color Accent(float shift)
        {
            if (theme != 0) return accents[theme];
            double a = ((Environment.TickCount % 6000) / 6000.0 - shift) * 2.0 * Math.PI;
            return new Color(Wave(a), Wave(a - 2.0944), Wave(a + 2.0944), 1f);
        }

        private static float Wave(double a) { return 0.72f + 0.28f * (float)Math.Cos(a); }

        private static GUIStyle Style(int alignment, bool wrap)
        {
            GUIStyle style = new GUIStyle();
            style.richText = true;
            style.wordWrap = wrap;
            PropertyInfo p = typeof(GUIStyle).GetProperty("alignment");
            p.SetValue(style, Enum.ToObject(p.PropertyType, alignment), null);
            return style;
        }

        // A flat box with rounded corners
        private static void Fill(float x, float y, float w, float h, Color c, float radius)
        {
            Rect r = new Rect(x, y, w, h);
            if (rounded != null)
                rounded.Invoke(null, new object[] { r, Texture2D.whiteTexture,
                    Enum.ToObject(rounded.GetParameters()[2].ParameterType, 0), true, 0f, c, 0f, radius });
            else
            {
                GUI.color = c;
                GUI.DrawTexture(r, Texture2D.whiteTexture);
                GUI.color = Color.white;
            }
        }

        private static void Text(float x, float y, float w, float h, string text, string hex, int size, GUIStyle style)
        {
            GUI.Label(new Rect(x, y, w, h), "<size=" + size + "><color=" + hex + ">" + text + "</color></size>", style);
        }

        private static bool Button(float x, float y, float w, float h, string text, bool filled)
        {
            Rect r = new Rect(x, y, w, h);
            bool hover = r.Contains(Event.current.mousePosition);
            Color c = new Color(1f, 1f, 1f, hover ? 0.17f : 0.08f);
            if (filled)
            {
                Color a = Accent(0f);
                c = new Color(a.r, a.g, a.b, hover ? 0.82f : 1f);
            }
            Fill(x, y, w, h, c, 6f);
            string hex = filled ? "#0B0B12" : "#E8E8F0";
            return GUI.Button(r, "<size=11><b><color=" + hex + ">" + text + "</color></b></size>", center);
        }

        private static void Chip(float x, string name, bool pressed)
        {
            Fill(x, 118f, 45.3f, 18f, pressed ? Accent(0f) : new Color(1f, 1f, 1f, 0.05f), 5f);
            Text(x, 118f, 45.3f, 18f, name, pressed ? "#0B0B12" : "#77778A", 10, center);
        }

        // Draws the panel on the PC window. F1 hides or shows it.
        private void OnGUI()
        {
            Event e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.F1) hidden = !hidden;
            if (hidden) return;
            if (left == null)
            {
                left = Style(0, true);
                center = Style(4, false);
                right = Style(2, false);
            }

            if (!on)
            {
                Fill(16f, 16f, 320f, 68f, new Color(0.065f, 0.065f, 0.09f, 0.96f), 12f);
                Text(30f, 26f, 180f, 18f, "<b>GHOST HOPPER: OFF</b>", "#FF7A80", 12, left);
                Text(174f, 28f, 148f, 16f, "VR: hold both sticks down", "#66667A", 10, right);
                if (Button(30f, 50f, 144f, 24f, "Turn on", true)) Toggle();
                if (Button(178f, 50f, 144f, 24f, "Leave room", false)) Leave();
                return;
            }

            Fill(16f, 16f, 320f, 332f, new Color(0.065f, 0.065f, 0.09f, 0.96f), 12f);
            Text(30f, 28f, 200f, 22f, "<b>GHOST HOPPER</b>", "#FFFFFF", 15, left);
            Text(192f, 31f, 130f, 18f, "F1 hide  |  sticks off", "#66667A", 10, right);
            for (int i = 0; i < 29; i++)
                Fill(30f + i * 10f, 52f, i == 28 ? 12f : 10f, 2f, Accent(i / 40f), 0f);

            bool error = status.StartsWith("ERROR");
            Fill(30f, 62f, 292f, 48f, new Color(1f, 1f, 1f, 0.05f), 8f);
            Text(40f, 69f, 272f, error ? 40f : 18f, status, color, error ? 11 : 13, left);
            if (!error)
                Text(40f, 90f, 272f, 16f, room == "none" ? "Not in a room" : "Room  " + room, "#8E8EA0", 11, left);

            if (!error)
                Text(180f, 90f, 132f, 16f, "wrist screen: " + wristPlace, "#66667A", 10, right);

            Chip(30f, "L GRIP", leftGrip);
            Chip(79.3f, "R GRIP", rightGrip);
            Chip(128.6f, "L TRIG", leftTrigger);
            Chip(177.9f, "R TRIG", rightTrigger);
            Chip(227.2f, "L STICK", leftStick);
            Chip(276.5f, "R STICK", rightStick);
            if (held > 0f && !waitForRelease)
                Fill(30f, 140f, 292f * (held > 1f ? 1f : held), 2f, Accent(0f), 0f);

            if (Button(30f, 146f, 292f, 34f, search == null ? "Find a ghost room" : "Stop", on))
            {
                if (search == null) Begin(null);
                else StopSearch("Stopped.");
            }

            for (int i = 0; i < codes.Length; i++)
                if (Button(30f + (i % 5) * 59.2f, 188f + (i / 5) * 30f, 55.2f, 26f, codes[i], room == codes[i]))
                    Begin(codes[i]);

            if (Button(30f, 252f, 94f, 24f, "Theme: " + themeNames[theme], false))
            {
                theme = (theme + 1) % themeNames.Length;
                PlayerPrefs.SetInt("GhostHopperTheme", theme);
            }
            if (Button(129f, 252f, 94f, 24f, "Leave room", false)) Leave();
            if (Button(228f, 252f, 94f, 24f, "Turn off", false)) Toggle();

            if (Button(30f, 282f, 292f, 26f, "Set up joysticks", learned.Count == 0)) StartSetup();
            // Move the wrist screen until it sits right
            if (Button(30f, 312f, 70f, 24f, "To elbow", false)) Move(2, 0);
            if (Button(104f, 312f, 70f, 24f, "To hand", false)) Move(-2, 0);
            if (Button(178f, 312f, 70f, 24f, "Higher", false)) Move(0, 1);
            if (Button(252f, 312f, 70f, 24f, "Lower", false)) Move(0, -1);
        }

        private void Leave()
        {
            if (broken) return;
            if (search != null) StopSearch("Stopped.");
            try
            {
                if (!InRoom()) { Say("Not in a room.", "#FFFFFF"); return; }
                Call(Singleton("NetworkSystem"), "ReturnToSinglePlayer", null);
                Say("Left the room.", "#FFFFFF");
            }
            catch (Exception ex) { Fail(ex); }
        }

        // Starts a search. With no code it tries the whole list.
        private void Begin(string only)
        {
            if (broken || !on) return;
            if (search != null) StopCoroutine(search);
            search = StartCoroutine(Guard(FindRoom(only)));
        }

        private void StopSearch(string message)
        {
            if (search != null) StopCoroutine(search);
            search = null;
            Say(message, "#FFFFFF");
        }

        private void Toggle()
        {
            on = !on;
            held = 0f;
            waitForRelease = true;
            if (search != null)
            {
                StopCoroutine(search);
                search = null;
            }
            if (!on) offShown = 2f;
            if (broken) return;
            if (on) Say("Ready. Hold grips + triggers.", "#FFFFFF");
            else Say("Turned off.", "#FF7A80");
        }

        private void Fail(Exception e)
        {
            Say("ERROR: " + e.GetBaseException().Message, "#FF5C63");
            Logger.LogError("Ghost Hopper stopped: " + e);
        }

        // Catches errors that happen while searching, so they show on screen
        private IEnumerator Guard(IEnumerator inner)
        {
            yield return null;
            while (true)
            {
                try { if (!inner.MoveNext()) yield break; }
                catch (Exception e) { search = null; Fail(e); yield break; }
                yield return inner.Current;
            }
        }

        private void Update()
        {
            if (broken) return;
            try { Check(); }
            catch (Exception e)
            {
                broken = true;
                Fail(e);
            }
        }

        private void Check()
        {
            object input = Singleton("ControllerInputPoller");
            if (input == null || Singleton("NetworkSystem") == null) return;
            if (status == "Waiting for the game...")
                Say("Ready. Hold grips + triggers.", "#FFFFFF");

            leftGrip = (bool)Get(input, "leftGrab");
            rightGrip = (bool)Get(input, "rightGrab");
            leftTrigger = (float)Get(input, "leftControllerIndexFloat") > 0.5f;
            rightTrigger = (float)Get(input, "rightControllerIndexFloat") > 0.5f;
            room = InRoom() ? RoomName() : "none";

            // Hold both joysticks down for 1 second to turn everything off or on
            if (setup != 0) { RunSetup(input); return; }
            Dictionary<string, bool> mine = learned.Count > 0 ? ReadInputs(input, learned) : new Dictionary<string, bool>();
            leftStick = StickDown(input, "Left") || LearnedDown(mine, "L|");
            rightStick = StickDown(input, "Right") || LearnedDown(mine, "R|");
            sticks = leftStick && rightStick;
            if (!sticks)
            {
                offHeld = 0f;
                offWait = false;
            }
            else if (!offWait && (offHeld += Time.deltaTime) >= 1f)
            {
                offWait = true;
                Toggle();
                Buzz(on ? 0.15f : 0.6f); // short buzz is on, long buzz is off
            }

            if (!on || !(leftGrip && rightGrip && leftTrigger && rightTrigger))
            {
                held = 0f;
                waitForRelease = false;
                return;
            }

            held += Time.deltaTime;
            if (waitForRelease || held < 1f) return;
            waitForRelease = true;
            Buzz();

            if (search != null) StopSearch("Stopped.");
            else Begin(null);
        }

        private IEnumerator FindRoom(string only)
        {
            if (only != null && InRoom() && RoomName() == only)
            {
                Say("Already in " + only + ".", "#5CFF9A");
                search = null;
                yield break;
            }
            string[] list = only == null ? codes : new[] { only };
            int start = only == null && InRoom() ? Array.IndexOf(codes, RoomName()) + 1 : 0;

            for (int i = 0; i < list.Length; i++)
            {
                string code = list[(start + i) % list.Length];

                Say("Checking " + code + "...", "#FFD75E");
                Logger.LogInfo("Checking " + code);
                Answer answer = Join(code);

                for (float t = 0f; t < 8f; t += Time.deltaTime)
                {
                    if (InRoom() && RoomName() == code)
                    {
                        Buzz();
                        Say("Joined " + code + "!", "#5CFF9A");
                        search = null;
                        yield break;
                    }
                    // Full or failed: go straight to the next one
                    if (answer.result != null && answer.result.StartsWith("Failed")) break;
                    yield return null;
                }
                yield return new WaitForSeconds(0.5f);
            }
            Say(only == null ? "No open room found." : "Couldn't join " + only + ". It may be full.", "#FF9F5C");
            Logger.LogInfo("No open room found");
            search = null;
        }

        private bool InRoom() { return (bool)Get(Singleton("NetworkSystem"), "InRoom"); }
        private string RoomName() { return (string)Get(Singleton("NetworkSystem"), "RoomName"); }

        private void Buzz(float seconds = 0.2f)
        {
            object tagger = Singleton("GorillaTagger");
            if (tagger == null) return;
            MethodInfo m = tagger.GetType().GetMethod("StartVibration");
            if (m == null) return;
            m.Invoke(tagger, new object[] { true, 0.5f, seconds });
            m.Invoke(tagger, new object[] { false, 0.5f, seconds });
        }

        // The game is read by name at runtime, so no game files are needed to build this
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static object Singleton(string typeName)
        {
            Type type = Type.GetType(typeName + ", Assembly-CSharp", true);
            object value;
            if (TryRead(type, null, "instance", out value)) return value;
            if (TryRead(type, null, "Instance", out value)) return value;
            throw new MissingMemberException(typeName, "Instance");
        }

        private static object Get(object target, string name)
        {
            object value;
            if (TryRead(target.GetType(), target, name, out value)) return value;
            throw new MissingMemberException(target.GetType().Name, name);
        }

        private static bool TryRead(Type type, object target, string name, out object value)
        {
            for (; type != null; type = type.BaseType)
            {
                FieldInfo f = type.GetField(name, All);
                if (f != null) { value = f.GetValue(target); return true; }
                PropertyInfo p = type.GetProperty(name, All);
                if (p != null) { value = p.GetValue(target, null); return true; }
            }
            value = null;
            return false;
        }

        // Calls a method, filling any extra arguments with their defaults
        private static void Call(object target, string name, string code)
        {
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                foreach (MethodInfo m in type.GetMethods(All))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (m.Name != name) continue;
                    if (code != null && (ps.Length == 0 || ps[0].ParameterType != typeof(string))) continue;

                    object[] args = new object[ps.Length];
                    for (int i = 0; i < ps.Length; i++)
                    {
                        Type pt = ps[i].ParameterType;
                        if (i == 0 && code != null) args[i] = code;
                        else if (pt.IsEnum && pt.Name == "JoinType") args[i] = Enum.Parse(pt, "Solo");
                        else if (ps[i].IsOptional) args[i] = ps[i].DefaultValue;
                        else args[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
                    }
                    m.Invoke(target, args);
                    return;
                }
            }
            throw new MissingMethodException(target.GetType().Name, name);
        }
    }
}
