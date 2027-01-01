using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(UnlimitedTextFix.UnlimitedTextFixMod), "UnlimitedTextFix", "0.2.0", "XingMang")]
[assembly: MelonGame("gogh Japan", "gogh")]

namespace UnlimitedTextFix
{
    /// <summary>
    /// 独立补丁 mod：不改 GoghUnlimitedText 原 dll，只把输入框长度限制解锁。
    /// 9 条 patch；OnEnable 回调直接解锁单实例（<5ms），完整扫描仅作兜底。
    /// patch<9 兜底 2s；patch=9 兜底 10s；legacy=不干预，交回原 2s 扫描。
    /// </summary>
    public class UnlimitedTextFixMod : MelonMod
    {
        private const string Tag = "[UTF] ";
        private const int ExpectedPatches = 9;
        private static HarmonyLib.Harmony _h;
        private static MelonPreferences_Category _cat;
        private static MelonPreferences_Entry<bool> _pEnabled;
        private static MelonPreferences_Entry<string> _pMode;
        private static MelonPreferences_Entry<bool> _pVerbose;
        private static bool Enabled = true;
        private static bool Verbose;
        private static string Mode = "on-demand";
        private static string _lastLoggedMode;
        private static int PatchCount;
        private static Type TmpType;
        private static Type UguiType;
        private static float _lastFallback;
        private static ConditionalWeakTable<object, object> _processed = new ConditionalWeakTable<object, object>();
        private static readonly HashSet<int> _processedIds = new HashSet<int>();
        private static readonly Queue<object> _queue = new Queue<object>();
        private static bool _initialCollected;
        private static int _frame = -1;
        private static int _frameCount;
        private static readonly HashSet<string> _patchedLabels = new HashSet<string>();
        private static readonly HashSet<string> _failedLogged = new HashSet<string>();
        private static readonly Dictionary<string, List<Type>> _typeCandidates = new Dictionary<string, List<Type>>();
        private static readonly Dictionary<string, Type> _resolved = new Dictionary<string, Type>();
        private static int _patchAttempts;
        private static float _nextPatchRetry;
        private static bool _fastCollectMode; // R4：collect 超 5ms 后置真；v3 起只作日志标记，过滤不再绕行
        private static readonly HashSet<int> _deadIds = new HashSet<int>();            // 丙：失败/不可识别候选，同场景内不再重扫
        private static readonly HashSet<int> _rejectFirstLogged = new HashSet<int>();  // 丙：每候选首次诊断必打
        private static readonly Dictionary<string, int> _rejectTypeCount = new Dictionary<string, int>();
        private static readonly HashSet<string> _writeDiagnosticLogged = new HashSet<string>();
        private static readonly HashSet<string> _limitFailLogged = new HashSet<string>();
        private const int RejectLogEvery = 20;  // 丙：同类型同原因，首次之后每 1/20 采样
        private const int DeadIdCap = 4096;     // 丙：dead 集上限，防超长会话无界增长
        private const BindingFlags MemberFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly HashSet<string> _nativeDiagLogged = new HashSet<string>();  // 丁：原生写每类一次诊断

        // 丁：原生字段偏移常量兜底（dump 实测，见报告「丁」一节）
        private const int TmpLimitOffset = 0x19C;   // dump.cs:1957516 TMPro.TMP_InputField.m_CharacterLimit
        private const int UguiLimitOffset = 0x134;  // dump.cs:2248312 UnityEngine.UI.InputField.m_CharacterLimit
        private const int MaxSaneLimit = 1000000;   // 丁安全闸：读到的上限必须落在此区间，否则判定位错
        private const int MaxSaneOffset = 0x1000;   // 丁安全闸：运行时查到的偏移必须落在此区间

        public override void OnInitializeMelon()
        {
            try
            {
                _cat = MelonPreferences.CreateCategory("UnlimitedTextFix", "Unlimited Text Fix");
                _pEnabled = _cat.CreateEntry("Enabled", true, "一键关");
                _pMode = _cat.CreateEntry("ScanMode", "on-demand", "on-demand / legacy");
                _pVerbose = _cat.CreateEntry("VerboseLog", false, "逐条 scan 日志（默认只记 >2ms 或新解锁批次）");
                Enabled = _pEnabled == null || _pEnabled.Value;
                Verbose = _pVerbose != null && _pVerbose.Value;
                Mode = ReadMode();
                _h = new HarmonyLib.Harmony("com.xingmang.unlimitedtextfix");
                TryPatchAll();
                LogMode();
                MelonLogger.Msg(Tag + "v" + Info.Version + " loaded");
            }
            catch (Exception e)
            {
                MelonLogger.Warning(Tag + "init: " + e.Message);
            }
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            _processed = new ConditionalWeakTable<object, object>();
            _processedIds.Clear();
            _deadIds.Clear();            // 丙：场景切换清空 dead 集（与 _fastCollectMode 复位同处）
            _rejectFirstLogged.Clear();
            _rejectTypeCount.Clear();
            _queue.Clear();
            _initialCollected = false;
            _frame = -1;
            _frameCount = 0;
            _fastCollectMode = false;
            _nativeDiagLogged.Clear();   // 丁：新场景重新允许每类一次原生写诊断
            _lastFallback = Time.realtimeSinceStartup;
            if (PatchCount < ExpectedPatches) TryPatchAll();
        }

        public override void OnUpdate()
        {
            try
            {
                Enabled = _pEnabled == null || _pEnabled.Value;
                Verbose = _pVerbose != null && _pVerbose.Value;
                string m = ReadMode();
                if (m != Mode) { Mode = m; LogMode(); }
                if (!Active) return;
                float now = Time.realtimeSinceStartup;
                if (PatchCount < ExpectedPatches && now >= _nextPatchRetry && _patchAttempts < 6)
                {
                    _nextPatchRetry = now + 2f;
                    TryPatchAll();
                }
                if (Time.frameCount != _frame) { _frame = Time.frameCount; _frameCount = 0; }

                // 一次初始收集；之后只按帧处理 ≤10 个。patch<9 不再周期全扫。
                if (!_initialCollected)
                {
                    _initialCollected = true;
                    CollectAll("initial");
                }

                if (_queue.Count > 0) ProcessBatch("batch");

                // 只有 patch 齐时才保留 10s 兜底；patch 不全时仅初始扫描一次。
                if (PatchCount >= ExpectedPatches && now - _lastFallback >= 10f)
                {
                    _lastFallback = now;
                    CollectAll("fallback_10s");
                }
            }
            catch (Exception e) { MelonLogger.Warning(Tag + "update: " + e.Message); }
        }

        private static string ReadMode()
        {
            try
            {
                if (_pMode != null && !string.IsNullOrEmpty(_pMode.Value) && _pMode.Value.ToLowerInvariant() == "legacy")
                    return "legacy";
            }
            catch { }
            return "on-demand";
        }

        private static bool Active
        {
            get { try { return Enabled && ReadMode() == "on-demand"; } catch { return false; } }
        }

        private static void LogMode()
        {
            string key = Mode + "/" + PatchCount;
            if (key == _lastLoggedMode) return;
            _lastLoggedMode = key;
            MelonLogger.Msg(Tag + "mode=" + Mode + " patches=" + PatchCount + "/" + ExpectedPatches +
                " fallback=" + (PatchCount >= ExpectedPatches ? "10s" : "2s"));
        }

        // ---------------- patch registration ----------------

        private static void TryPatchAll()
        {
            if (_h == null) return;
            _patchAttempts++;
            if (PatchCount < ExpectedPatches) { _typeCandidates.Clear(); _resolved.Clear(); }
            TmpType = ResolveType("TMP_InputField", "TMPro.TMP_InputField", true);
            UguiType = ResolveType("InputField", "UnityEngine.UI.InputField", false);

            Patch(TmpType, "set_characterLimit", new[] { typeof(int) }, nameof(PrefixZero), null, "TMP.set_characterLimit");
            Patch(UguiType, "set_characterLimit", new[] { typeof(int) }, nameof(PrefixZero), null, "uGUI.set_characterLimit");
            Patch(TmpType, "OnEnable", Type.EmptyTypes, null, nameof(PostfixTmpEnable), "TMP.OnEnable");
            PatchFind("CommonInputFieldBehaviour", "Common.Prefabs.CommonInputField.CommonInputFieldBehaviour", "SetInputTextLengthLimit",
                new[] { typeof(int) }, nameof(PrefixZero), null, "CommonInputField");
            PatchFind("CommonValidationInputFieldBehaviour", "Common.Prefabs.CommonValidationInputField.CommonValidationInputFieldBehaviour", "SetInputTextLengthLimit",
                new[] { typeof(int) }, nameof(PrefixMax), null, "CommonValidationInputField");
            PatchFind("TextChatInputLengthDisplayBehaviour", "Project.HomeScene.RoomScene.TextChatObject.TextChatInputFieldObject.TextChatInputLengthDisplayBehaviour",
                "InitBehaviour", new[] { typeof(int) }, nameof(PrefixMax), null, "TextChatInputLength");
            PatchFind("MyMissionInputFieldObjectPresenter", "Project.HomeScene.RoomMultiScene.MyMissionUIObject.MyMissionInputFieldObject.MyMissionInputFieldObjectPresenter",
                "IsOverMaxLength", new[] { typeof(string), typeof(int) }, null, nameof(PostfixIsOverMax), "MyMission.IsOverMaxLength");
            PatchFind("MyMissionInputFieldObjectPresenter", "Project.HomeScene.RoomMultiScene.MyMissionUIObject.MyMissionInputFieldObject.MyMissionInputFieldObjectPresenter",
                "ShortenString", new[] { typeof(string), typeof(int) }, null, nameof(PostfixShorten), "MyMission.ShortenString");
            Patch(UguiType, "OnEnable", Type.EmptyTypes, null, nameof(PostfixUguiEnable), "uGUI.OnEnable");

            _lastFallback = Time.realtimeSinceStartup;
            LogMode();
        }

        private static void Patch(Type type, string method, Type[] args, string prefix, string postfix, string label)
        {
            try
            {
                if (_patchedLabels.Contains(label)) return;
                if (type == null)
                {
                    if (_failedLogged.Add(label)) MelonLogger.Warning(Tag + "patch fail " + label + ": type null");
                    return;
                }
                MethodInfo target = args == null || args.Length == 0
                    ? type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    : type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, args, null);
                if (target == null)
                {
                    if (_failedLogged.Add(label)) MelonLogger.Warning(Tag + "patch fail " + label + ": method null on " + type.FullName);
                    return;
                }
                HarmonyMethod pre = prefix == null ? null : new HarmonyMethod(typeof(UnlimitedTextFixMod).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic));
                HarmonyMethod post = postfix == null ? null : new HarmonyMethod(typeof(UnlimitedTextFixMod).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic));
                _h.Patch(target, prefix: pre, postfix: post);
                _patchedLabels.Add(label);
                PatchCount++;
                if (Verbose) MelonLogger.Msg(Tag + "patch " + label + " target=" + target.DeclaringType.FullName + "." + target.Name + " hit");
            }
            catch (Exception e)
            {
                if (_failedLogged.Add(label)) MelonLogger.Warning(Tag + "patch fail " + label + ": " + e.Message);
            }
        }

        private static void PatchFind(string shortName, string managedFullName, string method, Type[] args, string prefix, string postfix, string label)
        {
            Patch(ResolveType(shortName, managedFullName, true), method, args, prefix, postfix, label);
        }

        // ---------------- patch bodies ----------------

        private static void PrefixZero(ref int __0)
        {
            if (Active) __0 = 0;
        }

        private static void PrefixMax(ref int __0)
        {
            if (Active) __0 = int.MaxValue;
        }

        private static void PostfixTmpEnable(object __instance)
        {
            ScanOne(__instance, "tmp_onenable");
        }

        private static void PostfixUguiEnable(object __instance)
        {
            ScanOne(__instance, "ugui_onenable");
        }

        private static void PostfixIsOverMax(ref bool __result)
        {
            if (Active) __result = false;
        }

        private static void PostfixShorten(string __0, ref string __result)
        {
            if (Active) __result = __0;
        }

        // ---------------- unlock / scan (incremental) ----------------

        private static void ScanOne(object instance, string reason)
        {
            if (!Active || instance == null) return;
            try
            {
                if (Time.frameCount != _frame) { _frame = Time.frameCount; _frameCount = 0; }
                if (IsDead(instance)) return;                                  // 丙：已判死的候选同场景不再重扫
                if (IsProcessed(instance)) return;
                if (!IsUsable(instance)) { Reject(instance, ReadLimit(instance), "unusable"); return; }
                int limit = ReadLimit(instance);
                if (limit < 0) { MarkDead(instance); Reject(instance, limit, "limit_unreadable"); return; } // 乙：-1 不可识别
                if (limit == 0) { MarkProcessed(instance); return; }   // 已经无限制：不重复处理
                if (_frameCount >= 10) { _queue.Enqueue(instance); return; } // 每帧 ≤10
                Stopwatch sw = Stopwatch.StartNew();
                if (!UnlockOne(instance)) return;
                MarkProcessed(instance);
                _frameCount++;
                sw.Stop();
                LogScan(reason, sw, 1, true);
            }
            catch (Exception e)
            {
                MelonLogger.Warning(Tag + "scan " + reason + ": " + e.Message);
            }
        }

        private static void CollectAll(string reason)
        {
            if (!Active) return;
            Stopwatch sw = Stopwatch.StartNew();
            _queue.Clear();
            int newCount = 0, already = 0, skipped = 0;
            try
            {
                if (TmpType == null) TmpType = ResolveType("TMP_InputField", "TMPro.TMP_InputField", true);
                if (UguiType == null) UguiType = ResolveType("InputField", "UnityEngine.UI.InputField", false);
                // v3：快速模式不再绕过过滤（旧分支直接入队，是 already/skipped 结构性恒 0 的来源）。
                int a, s;
                newCount += EnqueueType(TmpType, out a, out s); already += a; skipped += s;
                newCount += EnqueueType(UguiType, out a, out s); already += a; skipped += s;
            }
            catch (Exception e) { MelonLogger.Warning(Tag + "collect: " + e.Message); }
            sw.Stop();
            double ms = sw.Elapsed.TotalMilliseconds;
            if (ms > 5.0) _fastCollectMode = true; // R4
            int candidates = newCount + already + skipped;
            // 丙：默认完全禁默。玩家不需要看 collect 统计，只有显式开 VerboseLog 才打。
            // （真解锁的那一行 `[UTF] write … ok=True` 是另一处，不受这里影响。）
            if (Verbose)
                MelonLogger.Msg(Tag + "collect reason=" + reason + " new=" + newCount + " already=" + already + " skipped=" + skipped +
                    " ms=" + ms.ToString("0.00") + " candidates=" + candidates + " queue=" + _queue.Count + " fast=" + _fastCollectMode +
                    " dead=" + _deadIds.Count);
        }

        private static int EnqueueType(Type type, out int already, out int skipped)
        {
            already = 0; skipped = 0;
            if (type == null) return 0;
            int n = 0;
            try
            {
                var arr = FindActive(type);
                if (arr == null) return 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch (Exception e) { MelonLogger.Warning(Tag + "enqueue_elem: " + e.Message); }
                    if (o == null) continue;
                    // 甲：入队前判型（managed 派生 / 原生类名三层），连 TMP/uGUI 家族都不是的直接拒并计数。
                    if (!IsCandidateType(o)) { skipped++; Reject(o, -1, "type_mismatch"); continue; }
                    if (IsProcessed(o)) { already++; continue; }
                    if (IsDead(o)) { skipped++; continue; }               // 丙：dead 集
                    if (!IsUsable(o)) { skipped++; Reject(o, ReadLimit(o), "unusable"); continue; }
                    int lim = ReadLimit(o);                               // 丁：managed 读不到走原生偏移读
                    if (lim < 0) { skipped++; MarkDead(o); Reject(o, lim, "limit_unreadable", "proxy=" + (PointerOf(o) != IntPtr.Zero)); continue; } // 乙：-1 不入队
                    if (lim == 0) { skipped++; continue; }                // 0 = 已无限制
                    _queue.Enqueue(o);
                    n++;
                }
            }
            catch (Exception e) { MelonLogger.Warning(Tag + "enqueue_scan: " + e.Message); }
            return n;
        }

        private static Il2CppReferenceArray<UnityEngine.Object> FindActive(Type type)
        {
            try
            {
                return UnityEngine.Object.FindObjectsByType(
                    Il2CppType.From(type), UnityEngine.FindObjectsInactive.Exclude, UnityEngine.FindObjectsSortMode.None);
            }
            catch
            {
                try { return Resources.FindObjectsOfTypeAll(Il2CppType.From(type)); }
                catch { return null; }
            }
        }

        private static void ProcessBatch(string reason)
        {
            if (!Active) return;
            int budget = 10 - _frameCount;
            if (budget <= 0) return;
            Stopwatch sw = Stopwatch.StartNew();
            int n = 0;
            try
            {
                while (_queue.Count > 0 && n < budget)
                {
                    object inst = _queue.Dequeue();
                    if (inst == null) continue;
                    if (!IsCandidateType(inst)) { Reject(inst, -1, "type_mismatch"); continue; }  // 甲
                    if (IsDead(inst)) continue;                                                   // 丙
                    if (IsProcessed(inst)) continue;
                    if (!IsUsable(inst)) { Reject(inst, ReadLimit(inst), "unusable"); continue; }
                    int lim = ReadLimit(inst);
                    if (lim < 0) { MarkDead(inst); Reject(inst, lim, "limit_unreadable"); continue; }  // 乙
                    if (lim == 0) { MarkProcessed(inst); continue; }
                    if (UnlockOne(inst)) { MarkProcessed(inst); n++; _frameCount++; }
                }
            }
            catch (Exception e) { MelonLogger.Warning(Tag + "batch: " + e.Message); }
            sw.Stop();
            if (n > 0)
                LogScan(reason, sw, n, false);
        }

        private static bool IsProcessed(object o)
        {
            try
            {
                if (o == null) return false;
                if (o is UnityEngine.Object uo)
                {
                    int id = uo.GetInstanceID();
                    if (!_processedIds.Contains(id)) return false;
                    // R3：实例 ID 可能复用；若对象当前仍有字符限制，移除标记重处理。
                    // 乙：只在 lim>0 时才回退；lim=-1 是「读不到」而非「还有限制」，不得把已处理对象打成死对象。
                    // 丁：这里同样用 ReadLimit，裸代理靠原生偏移读才能看出「还有限制」。
                    if (ReadLimit(uo) > 0)
                    {
                        _processedIds.Remove(id);
                        return false;
                    }
                    return true;
                }
                return _processed.TryGetValue(o, out _);
            }
            catch { return false; }
        }

        private static void MarkProcessed(object o)
        {
            try
            {
                if (o == null) return;
                if (o is UnityEngine.Object uo)
                {
                    int id = uo.GetInstanceID();
                    _processedIds.Add(id);
                }
                else if (!_processed.TryGetValue(o, out _))
                {
                    _processed.Add(o, new object());
                }
            }
            catch { }
        }

        // ---------------- v3：判型 / dead 集 / reject 诊断 ----------------

        /// <summary>
        /// 甲：入队判型。三层，任何一层过即算候选：
        /// 1) managed 类型严格等于解析出的 TMP_InputField / InputField；
        /// 2) managed 类型是它们的派生（真拿到具体代理类型时）；
        /// 3) 裸代理兜底：原生类名（含父类链）= TMPro.TMP_InputField / UnityEngine.UI.InputField。
        /// 第 3 层是必须的：FindObjectsByType 非泛型重载返回 Il2CppReferenceArray&lt;UnityEngine.Object&gt;，
        /// 元素代理按声明元素类型造，GetType() 恒为 UnityEngine.Object，靠 managed 类型永远认不出来。
        /// </summary>
        private static bool IsCandidateType(object o)
        {
            if (o == null) return false;
            try
            {
                Type t = o.GetType();
                if (TmpType != null && (t == TmpType || TmpType.IsAssignableFrom(t))) return true;
                if (UguiType != null && (t == UguiType || UguiType.IsAssignableFrom(t))) return true;
                return NativeFamily(o) != 0;
            }
            catch { return false; }
        }

        /// <summary>丙：同场景内已判死的候选（写入失败 / 上限不可读）不再重扫。</summary>
        private static bool IsDead(object o)
        {
            try
            {
                if (!(o is UnityEngine.Object uo)) return false;
                if (_deadIds.Count == 0) return false;
                return _deadIds.Contains(uo.GetInstanceID());
            }
            catch { return false; }
        }

        private static void MarkDead(object o)
        {
            try
            {
                if (!(o is UnityEngine.Object uo)) return;
                if (_deadIds.Count >= DeadIdCap) return;
                _deadIds.Add(uo.GetInstanceID());
            }
            catch { }
        }

        /// <summary>丙：每候选首次必打一行 reject；同类型同原因之后按 1/RejectLogEvery 采样限速。</summary>
        private static void Reject(object inst, int lim, string reason, string detail = null)
        {
            try
            {
                if (inst == null) return;
                Type t = inst.GetType();
                string typeName = t.FullName ?? t.Name;
                int id = -1;
                if (inst is UnityEngine.Object uo) { try { id = uo.GetInstanceID(); } catch { } }

                string key = typeName + "|" + reason;
                int cnt;
                _rejectTypeCount.TryGetValue(key, out cnt);
                cnt++;
                _rejectTypeCount[key] = cnt;

                bool first = id != -1 && _rejectFirstLogged.Count < DeadIdCap && _rejectFirstLogged.Add(id);
                if (!first && cnt % RejectLogEvery != 0) return;

                if (Verbose) MelonLogger.Msg(Tag + "reject id=" + id + " type=" + typeName + " lim=" + lim + " reason=" + reason
                    + " n=" + cnt + " first=" + first + (detail == null ? "" : " " + detail));
            }
            catch { }
        }

        private static void LogScan(string reason, Stopwatch sw, int n, bool direct)
        {
            double ms = sw.Elapsed.TotalMilliseconds;
            if (!Verbose) return;
            MelonLogger.Msg(Tag + "scan reason=" + reason + " ms=" + ms.ToString("0.00") +
                " inputs=" + n + " queue_left=" + _queue.Count);
        }

        private static bool IsUsable(object inst)
        {
            try
            {
                if (inst == null) return false;
                // 乙：成员缺失即不可用 —— 但裸代理（GetType()=UnityEngine.Object）本来就没有这些 managed 成员，
                // 此时改用原生类名判可用性：只有 TMP/uGUI InputField 家族才算可用，其它裸 Object 一律不可用。
                if (!HasMember(inst, "gameObject") && !HasMember(inst, "isActiveAndEnabled") && !HasMember(inst, "enabled"))
                    return NativeFamily(inst) != 0;
                object goObj = GetMember(inst, "gameObject");
                GameObject go = goObj as GameObject;
                if (go != null && !go.activeInHierarchy) return false;
                object active = GetMember(inst, "isActiveAndEnabled");
                if (active is bool b && !b) return false;
                object enabled = GetMember(inst, "enabled");
                if (enabled is bool e && !e) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>成员是否存在（区别于 GetMember 的“值为 null”）。</summary>
        private static bool HasMember(object o, string name)
        {
            try
            {
                if (o == null) return false;
                Type t = o.GetType();
                if (t.GetProperty(name, MemberFlags) != null) return true;
                if (t.GetField(name, MemberFlags) != null) return true;
                return t.GetMethod("get_" + name, MemberFlags, null, Type.EmptyTypes, null) != null;
            }
            catch { return false; }
        }

        private static int GetLimit(object inst)
        {
            if (inst == null) return -1;
            Type t = inst.GetType();
            try
            {
                PropertyInfo p = t.GetProperty("characterLimit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead)
                {
                    try
                    {
                        object v = p.GetValue(inst);
                        if (v != null) return Convert.ToInt32(v);
                    }
                    catch (Exception e) { LogLimitFail(t, e); }
                }

                PropertyInfo mp = t.GetProperty("m_CharacterLimit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (mp != null && mp.CanRead)
                {
                    try
                    {
                        object v = mp.GetValue(inst);
                        if (v != null) return Convert.ToInt32(v);
                    }
                    catch (Exception e) { LogLimitFail(t, e); }
                }

                FieldInfo f = t.GetField("m_CharacterLimit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null)
                {
                    try
                    {
                        object v = f.GetValue(inst);
                        if (v != null) return Convert.ToInt32(v);
                    }
                    catch (Exception e) { LogLimitFail(t, e); }
                }
            }
            catch (Exception e) { LogLimitFail(t, e); }
            return -1; // 乙：-1 = 不可识别（成员缺失/读取异常），调用方必须与 0 分流，不得入队
        }

        private static void LogLimitFail(Type t, Exception e)
        {
            try
            {
                string typeName = t?.FullName ?? t?.Name ?? "?";
                if (!_limitFailLogged.Add(typeName)) return;
                string msg = e?.Message ?? "";
                if (msg.Length > 80) msg = msg.Substring(0, 80);
                MelonLogger.Warning(Tag + "limitfail type=" + typeName + " ex=" + (e?.GetType().Name ?? "?") + " msg=" + msg);
            }
            catch { }
        }

        // ---------------- 丁：原生指针读写（裸代理兜底） ----------------
        // 背景：FindActive 用的是非泛型重载
        //   UnityEngine.Object.FindObjectsByType(Il2CppType.From(type), Exclude, None)
        // → 返回 Il2CppReferenceArray<UnityEngine.Object>，元素代理按「声明元素类型」造，
        //   所以 arr[i].GetType() 恒为 UnityEngine.Object，反射读不到 characterLimit（GetLimit 恒 -1）。
        // 结论：这类元素其实是真的 InputField，只是被代理成基类 —— 必须走原生指针 + 字段偏移写。

        private static IntPtr PointerOf(object o)
        {
            try
            {
                if (o is Il2CppObjectBase b)
                {
                    IntPtr p = b.Pointer;
                    return p;
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private static IntPtr ClassOf(object o)
        {
            try
            {
                IntPtr p = PointerOf(o);
                if (p == IntPtr.Zero) return IntPtr.Zero;
                return IL2CPP.il2cpp_object_get_class(p);
            }
            catch { return IntPtr.Zero; }
        }

        /// <summary>原生类全名，形如 "TMPro.TMP_InputField"。</summary>
        private static string NativeFullName(IntPtr klass)
        {
            try
            {
                if (klass == IntPtr.Zero) return null;
                IntPtr np = IL2CPP.il2cpp_class_get_name(klass);
                string name = np == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(np);
                if (string.IsNullOrEmpty(name)) return null;
                string ns = null;
                try
                {
                    IntPtr nsp = IL2CPP.il2cpp_class_get_namespace(klass);
                    if (nsp != IntPtr.Zero) ns = Marshal.PtrToStringAnsi(nsp);
                }
                catch { }
                return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            }
            catch { return null; }
        }

        /// <summary>沿父类链找输入框家族：0=未知 1=TMP_InputField 2=uGUI InputField。</summary>
        private static int NativeFamilyClass(IntPtr klass)
        {
            try
            {
                for (int i = 0; i < 16 && klass != IntPtr.Zero; i++)
                {
                    string n = NativeFullName(klass);
                    if (n != null)
                    {
                        int dot = n.LastIndexOf('.');
                        string simple = dot < 0 ? n : n.Substring(dot + 1);
                        if (simple == "TMP_InputField") return 1;
                        if (n == "UnityEngine.UI.InputField") return 2;
                        if (dot < 0 && simple == "InputField") return 2; // 命名空间被剥掉的 uGUI 代理
                    }
                    klass = IL2CPP.il2cpp_class_get_parent(klass);
                }
            }
            catch { }
            return 0;
        }

        private static int NativeFamily(object o)
        {
            try { return NativeFamilyClass(ClassOf(o)); } catch { return 0; }
        }

        private static long RawToLong(object raw)
        {
            try
            {
                if (raw is IntPtr ip) return ip.ToInt64();
                if (raw is UIntPtr up) return (long)up.ToUInt64();
                if (raw is long l) return l;
                if (raw is int i) return i;
                if (raw is uint u) return u;
                if (raw is ulong ul) return (long)ul;
                return Convert.ToInt64(raw);
            }
            catch { return -1; }
        }

        /// <summary>运行时查 m_CharacterLimit 偏移；查不到用 dump 常量兜底。</summary>
        private static int ResolveLimitOffset(IntPtr klass, out string via)
        {
            via = null;
            try
            {
                IntPtr f = IL2CPP.il2cpp_class_get_field_from_name(klass, "m_CharacterLimit");
                if (f != IntPtr.Zero)
                {
                    long off = RawToLong(IL2CPP.il2cpp_field_get_offset(f));
                    if (off >= 0x40 && off <= MaxSaneOffset) { via = "field"; return (int)off; }
                }
            }
            catch { }
            int fam = NativeFamilyClass(klass);
            if (fam == 1) { via = "const_tmp"; return TmpLimitOffset; }
            if (fam == 2) { via = "const_ugui"; return UguiLimitOffset; }
            return -1;
        }

        /// <summary>原生读 characterLimit；失败返回 false（调用方回落到 -1）。</summary>
        private static bool TryNativeLimit(object o, out int value, out int offset, out string via)
        {
            value = -1; offset = -1; via = null;
            try
            {
                IntPtr p = PointerOf(o);
                if (p == IntPtr.Zero) return false;
                IntPtr klass = IL2CPP.il2cpp_object_get_class(p);
                int off = ResolveLimitOffset(klass, out via);
                if (off < 0) return false;
                offset = off;
                value = Marshal.ReadInt32(p, off);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 原生写 0。三道闸：偏移可解析 → 读到的 before 落在 0..MaxSaneLimit → 写后 after==0。
        /// 任一闸不过都不写（或写了立刻判定失败），把原因带出去给 Reject。
        /// </summary>
        private static bool TryNativeWrite(object o, out int before, out int after, out int offset, out string via, out string fail)
        {
            before = -1; after = -1; offset = -1; via = null; fail = null;
            int cur;
            if (!TryNativeLimit(o, out cur, out offset, out via)) { fail = "nooffset"; return false; }
            before = cur;
            if (cur < 0 || cur > MaxSaneLimit) { fail = "offset_guard"; return false; }
            IntPtr p = PointerOf(o);
            if (p == IntPtr.Zero) { fail = "noptr"; return false; }
            try
            {
                Marshal.WriteInt32(p, offset, 0);
                after = Marshal.ReadInt32(p, offset);
            }
            catch (Exception e) { fail = "native_ex:" + e.GetType().Name; return false; }
            return after == 0;
        }

        /// <summary>统一读上限：managed 反射优先，读不到（-1）再走原生偏移读。</summary>
        private static int ReadLimit(object o)
        {
            int lim = GetLimit(o);
            if (lim >= 0) return lim;
            int nv, noff;
            string nvia;
            if (TryNativeLimit(o, out nv, out noff, out nvia)) return nv;
            return -1;
        }

        private static bool WriteManaged(object o)
        {
            try { return SetMemberWithDiagnostics(o, 0); } catch { return false; }
        }

        /// <summary>丁：原生写每类每路径只打一行诊断。</summary>
        private static void LogNativeOnce(object o, string result, int before, int after, int offset, string via)
        {
            try
            {
                string typeName = NativeFullName(ClassOf(o)) ?? "?";
                string key = typeName + "|" + via;
                if (!_nativeDiagLogged.Add(key)) return;
                if (Verbose) MelonLogger.Msg(Tag + "native type=" + typeName + " via=" + (via ?? "?") +
                    " off=" + (offset < 0 ? "?" : "0x" + offset.ToString("X")) +
                    " before=" + before + " after=" + after + " " + result);
            }
            catch { }
        }

        private static object GetMember(object o, string name)
        {
            try
            {
                Type t = o.GetType();
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead) return p.GetValue(o);
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(o);
                MethodInfo m = t.GetMethod("get_" + name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                return m == null ? null : m.Invoke(o, null);
            }
            catch { return null; }
        }

        private static bool UnlockOne(object inst)
        {
            if (inst == null) return false;
            // 乙 + 丁：managed 读不到（裸代理）时走原生偏移读，只有两条路都读不到才判死。
            int before = ReadLimit(inst);

            if (before < 0)
            {
                MarkDead(inst);
                Reject(inst, before, "limit_unreadable", "proxy=" + (PointerOf(inst) != IntPtr.Zero));
                return false;
            }

            // 丁：managed 反射优先（真拿到具体代理类型时它能跑），原生指针写兜底（裸代理唯一可行路径）。
            string viaUsed = "managed";
            if (!WriteManaged(inst))
            {
                int nb, na, noff;
                string nvia, nfail;
                bool nOk = TryNativeWrite(inst, out nb, out na, out noff, out nvia, out nfail);
                viaUsed = "native:" + (nvia ?? nfail ?? "?") + (noff < 0 ? "" : ":0x" + noff.ToString("X"));
                LogNativeOnce(inst, nOk ? "ok=True" : "ok=False", nb, na, noff, nvia ?? nfail);
                if (!nOk)
                {
                    MarkDead(inst);
                    Reject(inst, na, nfail == "offset_guard" ? "offset_guard" : "write_rejected",
                        "before=" + before + " after=" + na + " via=" + viaUsed + " fail=" + (nfail ?? "?"));
                    return false;
                }
                if (nb >= 0) before = nb;
            }

            int after = ReadLimit(inst);
            if (after != 0)
            {
                // H1：失败不写 _processedIds；丙：进 dead 集，本场景不再重扫，每候选首次必打一行诊断。
                MarkDead(inst);
                Reject(inst, after, "write_rejected", "before=" + before + " after=" + after + " via=" + viaUsed);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 诊断性写入：对 characterLimit/m_CharacterLimit 尝试 prop/field/method 三条路径，
        /// 每类型只打一行 [UTF] write type=... path=... ok=... before=... after=... 。
        /// </summary>
        private static bool SetMemberWithDiagnostics(object o, int value)
        {
            if (o == null) return false;
            Type t = o.GetType();
            string typeName = t.FullName ?? t.Name;
            int before = GetLimit(o);
            string pathUsed = "none";
            bool ok = false;

            // 尝试 characterLimit 三条路径
            if (TryWritePath(o, t, "characterLimit", value)) { pathUsed = "prop"; ok = true; }
            else if (TryWritePath(o, t, "characterLimit", value, true)) { pathUsed = "field"; ok = true; }
            else if (TryWritePath(o, t, "characterLimit", value, false, true)) { pathUsed = "method"; ok = true; }
            // 尝试 m_CharacterLimit 三条路径
            else if (TryWritePath(o, t, "m_CharacterLimit", value)) { pathUsed = "prop"; ok = true; }
            else if (TryWritePath(o, t, "m_CharacterLimit", value, true)) { pathUsed = "field"; ok = true; }
            else if (TryWritePath(o, t, "m_CharacterLimit", value, false, true)) { pathUsed = "method"; ok = true; }

            if (_writeDiagnosticLogged.Add(typeName))
            {
                string kind = typeName.Contains("TMPro") ? "TMP" : (typeName.Contains("UnityEngine.UI") ? "uGUI" : "other");
                bool isWrapper = typeName.StartsWith("Il2Cpp", StringComparison.Ordinal);
                bool hasMcl = t.GetField("m_CharacterLimit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) != null
                           || t.GetProperty("m_CharacterLimit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) != null;
                int after = GetLimit(o);
                if (Verbose) MelonLogger.Msg(Tag + "write type=" + typeName + " path=" + pathUsed + " ok=" + ok + " before=" + before + " after=" + after
                    + " kind=" + kind + " wrapper=" + isWrapper + " has_mcl=" + hasMcl);
            }

            return ok;
        }

        private static bool TryWritePath(object o, Type t, string name, int value, bool asField = false, bool asMethod = false)
        {
            try
            {
                if (!asField && !asMethod)
                {
                    PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (p != null && p.CanWrite)
                    {
                        p.SetValue(o, value);
                        if (GetLimit(o) == value) return true;
                    }
                }
                else if (asField)
                {
                    FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null)
                    {
                        f.SetValue(o, value);
                        if (GetLimit(o) == value) return true;
                    }
                }
                else if (asMethod)
                {
                    MethodInfo m = t.GetMethod("set_" + name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                    if (m == null)
                        m = t.GetMethod("set_" + name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Il2CppSystem.Int32) }, null);
                    if (m != null)
                    {
                        m.Invoke(o, new object[] { value });
                        if (GetLimit(o) == value) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static void SetMember(object o, string name, int value)
        {
            try
            {
                Type t = o.GetType();
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanWrite) { p.SetValue(o, value); return; }
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { f.SetValue(o, value); return; }
                MethodInfo m = t.GetMethod("set_" + name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                if (m != null) m.Invoke(o, new object[] { value });
            }
            catch { }
        }

        private static Type ResolveType(string shortName, string managedFullName, bool preferIl2Cpp)
        {
            string key = shortName + "|" + (preferIl2Cpp ? "il2" : "managed");
            if (_resolved.TryGetValue(key, out Type cached) && cached != null) return cached;
            List<Type> cands = Candidates(shortName);
            Type il2 = null, exact = null, first = null;
            for (int i = 0; i < cands.Count; i++)
            {
                Type t = cands[i];
                if (t == null) continue;
                if (first == null) first = t;
                if (t.FullName == managedFullName) exact = t;
                if (t.FullName != null && t.FullName.StartsWith("Il2Cpp", StringComparison.Ordinal)) il2 = t;
            }
            Type chosen = preferIl2Cpp ? (il2 ?? exact ?? first) : (exact ?? il2 ?? first);
            if (chosen != null)
            {
                _resolved[key] = chosen;
                if (Verbose) MelonLogger.Msg(Tag + "resolve " + shortName + " -> " + chosen.FullName);
            }
            else if (_failedLogged.Add("resolve:" + shortName))
            {
                MelonLogger.Warning(Tag + "resolve fail " + shortName + " candidates=" + cands.Count);
            }
            return chosen;
        }

        private static List<Type> Candidates(string shortName)
        {
            if (_typeCandidates.TryGetValue(shortName, out List<Type> cached) && cached.Count > 0) return cached;
            var list = new List<Type>();
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int a = 0; a < asms.Length; a++)
            {
                Type[] ts;
                try { ts = asms[a].GetTypes(); }
                catch (ReflectionTypeLoadException e) { ts = e.Types; }
                catch { continue; }
                if (ts == null) continue;
                for (int i = 0; i < ts.Length; i++)
                {
                    Type t = ts[i];
                    if (t == null) continue;
                    if (t.Name == shortName || (t.FullName != null && t.FullName.EndsWith("." + shortName, StringComparison.Ordinal)))
                        list.Add(t);
                }
            }
            if (list.Count > 0) _typeCandidates[shortName] = list;
            return list;
        }

        private static Type FindType(string fullOrShort)
        {
            try
            {
                Type t = Type.GetType(fullOrShort, false);
                if (t != null) return t;
            }
            catch { }
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int a = 0; a < asms.Length; a++)
            {
                Type[] ts;
                try { ts = asms[a].GetTypes(); }
                catch (ReflectionTypeLoadException e) { ts = e.Types; }
                catch { continue; }
                if (ts == null) continue;
                for (int i = 0; i < ts.Length; i++)
                {
                    Type t = ts[i];
                    if (t == null) continue;
                    if (t.FullName == fullOrShort || t.Name == fullOrShort) return t;
                }
            }
            return null;
        }
    }
}
