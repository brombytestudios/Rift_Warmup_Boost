// Rift Warmup Boost: verkuerzt Beyonds "Rift world warm-up" nach dem Weltbetritt (nur Spieler).
//
// Befund (Beyond 0.131.19, IL von Beyond.dll gelesen):
// - Nach jedem Weltladen baut Beyond ein "Rift world kit" (63 Raeume, 61 Durchgaenge) als inaktive Kopien.
//   Das passiert im Hauptthread in BeyondPlugin.Update ueber die Pumpe "room preparation":
//   RiftRoomSessionCache.TickWarm(RemainingPreparation()).
// - RemainingPreparation() = max(0, 1,5 ms - schon verbrauchte Vorbereitungszeit dieses Frames). TickWarm ruft
//   PreparationWork.Step() so lange auf, bis 1,5 ms um sind oder 2048 Schritte (0x800) erreicht sind.
// - Die Arbeit ist fest (Server zweimal exakt 1.853.071 Schritte), also reine Hauptthread-Arbeit von wenigen Sekunden,
//   gestreckt auf 1,5 ms pro Frame: auf dem Server 123-125 s, beim Spieler 137-233 s, je nach Bildrate.
//
// Was das Plugin tut:
// - Prefix auf TickWarm: hebt das Budget dieses Aufrufs auf BudgetMs (Standard 8 ms), aber nur, wenn ein lokaler
//   Spieler im Spiel ist und nicht gerade teleportiert. Im Ladebildschirm bleibt Beyonds 1,5 ms, damit das Laden der
//   Umgebung (Objekte pro Frame) nicht langsamer wird.
// - Postfix: Hat der Aufruf Beyonds Grenze von 2048 Schritten erreicht und ist noch Budget uebrig, ruft es TickWarm
//   erneut auf (hoechstens 16 Aufrufe pro Frame). Beyond fuehrt dabei selbst Buch (Schritte, groesster Schritt,
//   Abschlussmeldung "Rift world kit Ready").
// - Wartet Beyond auf den Bauplan (Hintergrund-Thread) oder ist das Kit fertig, passiert nichts. Wartet es auf
//   asynchron ladende Assets (2048 Leerschritte in unter 1 ms), gibt es in diesem Frame keine Zusatzaufrufe.
// - An der Reihenfolge und am Inhalt der Arbeit aendert sich nichts, nur mehr Schritte pro Frame.
// - Findet es Beyonds Klassen nicht (andere Version), meldet es das einmal und tut nichts.
// Gebaut mit csc (.NET Framework 4, C# 5): Tools\RiftWarmupBoost\Build-RiftWarmupBoost.ps1
using System;
using System.Diagnostics;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Senfdeckel.RiftWarmupBoost
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency(BeyondGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public class RiftWarmupBoostPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "senfdeckel.riftwarmupboost";
        public const string PluginName = "Rift Warmup Boost";
        public const string PluginVersion = "1.0.0";
        const string BeyondGuid = "brom8.beyond";
        const string CacheTypeName = "Beyond.Plugin.World.RiftRoomSessionCache";
        const int BeyondStepCap = 2048;     // TickWarm: hoechstens 0x800 Schritte pro Aufruf
        const int MaxCallsPerFrame = 16;
        const double BeyondBudgetMs = 1.5;  // RemainingPreparation(): 1,5 ms pro Frame
        const double MinRealStepMs = 0.0005; // unter 0,5 µs im Mittel = Warteschritte, kein Weitermachen

        static ManualLogSource log;
        static ConfigEntry<bool> cEnabled;
        static ConfigEntry<float> cBudget;
        static ConfigEntry<int> cLogEvery;

        static MethodInfo mTickWarm;
        static FieldInfo fCurrent, fSteps, fStarted, fWork;
        static PropertyInfo pTerminal, pWaiting, pStatus;
        static bool ready, inLoop, broken;

        // pro Aufruf
        static bool boostThisCall;
        static long callStart, stepsBefore;

        // pro Kit (Weltbetritt)
        static object statSession;
        static int boostedFrames, extraCalls;
        static double boostedMs, maxFrameMs;
        static bool summarized;
        static float nextLog;

        // Austauschbar fuer den Offline-Test (ohne Unity gibt es keinen Spieler).
        internal static Func<bool> playerReady = PlayerInWorld;

        void Awake()
        {
            log = Logger;
            BindConfig(Config);
            Type cache = AccessTools.TypeByName(CacheTypeName);
            if (cache == null)
            {
                Logger.LogInfo("Beyond ist nicht geladen, nichts zu tun.");
                return;
            }
            string missing = BindBeyond(cache);
            if (missing.Length > 0)
            {
                Logger.LogWarning("Beyond hat sich geaendert, es fehlt:" + missing + ". Nicht aktiv, Beyonds Warm-up bleibt unveraendert.");
                return;
            }
            Apply(new Harmony(PluginGuid));
            Logger.LogInfo("Aktiv: Rift-Warm-up im Spiel mit " + Budget().ToString("0.0") + " ms pro Frame (Beyond: 1,5 ms)" +
                           (cEnabled.Value ? "." : ", aber in der Config ausgeschaltet."));
        }

        internal static void BindConfig(ConfigFile config)
        {
            cEnabled = config.Bind("1 - General", "Enabled", true,
                "Gives Beyond's rift world warm-up more time per frame while you are in the world, so it finishes sooner. " +
                "Off = Beyond's own 1.5 ms per frame.");
            cBudget = config.Bind("1 - General", "BudgetMs", 8f, new ConfigDescription(
                "Milliseconds per frame for the rift world warm-up while you are in the world (Beyond's own value: 1.5). " +
                "Higher = shorter warm-up, but fewer frames per second while it runs.",
                new AcceptableValueRange<float>(1.5f, 20f)));
            cLogEvery = config.Bind("2 - Log", "ProgressEverySeconds", 15, new ConfigDescription(
                "Write the warm-up progress to the log every N seconds (0 = only the summary at the end).",
                new AcceptableValueRange<int>(0, 600)));
        }

        // Sucht Beyonds Klassen und Felder. Rueckgabe: fehlende Teile ("" = alles da).
        internal static string BindBeyond(Type cache)
        {
            Type session = cache.GetNestedType("Session", BindingFlags.Public | BindingFlags.NonPublic);
            mTickWarm = AccessTools.Method(cache, "TickWarm", new Type[] { typeof(double) });
            fCurrent = AccessTools.Field(cache, "_current");
            pStatus = AccessTools.Property(cache, "WarmStatus");
            if (session != null)
            {
                fSteps = AccessTools.Field(session, "Steps");
                fStarted = AccessTools.Field(session, "Started");
                fWork = AccessTools.Field(session, "Work");
                pWaiting = AccessTools.Property(session, "WaitingForBlueprints");
                if (fWork != null) pTerminal = AccessTools.Property(fWork.FieldType, "Terminal");
            }
            string missing = "";
            if (session == null) missing += " Session";
            if (mTickWarm == null || !mTickWarm.IsStatic || mTickWarm.ReturnType != typeof(void)) missing += " TickWarm(double)";
            if (fCurrent == null || fCurrent.FieldType != session) missing += " _current";
            if (fSteps == null || fSteps.FieldType != typeof(long)) missing += " Steps";
            if (fStarted == null || fStarted.FieldType != typeof(long)) missing += " Started";
            if (pTerminal == null || pTerminal.PropertyType != typeof(bool)) missing += " Work.Terminal";
            if (pWaiting == null || pWaiting.PropertyType != typeof(bool)) missing += " WaitingForBlueprints";
            if (pStatus == null || pStatus.PropertyType != typeof(string)) missing += " WarmStatus";
            return missing;
        }

        internal static void Apply(Harmony harmony)
        {
            harmony.Patch(mTickWarm,
                new HarmonyMethod(typeof(RiftWarmupBoostPlugin), "TickPrefix"),
                new HarmonyMethod(typeof(RiftWarmupBoostPlugin), "TickPostfix"));
            ready = true;
        }

        static double Budget()
        {
            double b = cBudget.Value;
            if (b < BeyondBudgetMs) b = BeyondBudgetMs;
            if (b > 20) b = 20;
            return b;
        }

        static double MsSince(long t)
        {
            return (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;
        }

        static bool PlayerInWorld()
        {
            Player p = Player.m_localPlayer;
            if (p == null) return false;
            return !p.IsTeleporting();
        }

        // __0 = budgetMilliseconds (Beyonds RemainingPreparation())
        static void TickPrefix(ref double __0)
        {
            boostThisCall = false;
            if (inLoop || broken || !cEnabled.Value) return;
            try
            {
                object s = fCurrent.GetValue(null);
                if (s == null || !playerReady()) return;
                double b = Budget();
                if (b <= __0) return;
                __0 = b;
                boostThisCall = true;
                callStart = Stopwatch.GetTimestamp();
                stepsBefore = (long)fSteps.GetValue(s);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        static void TickPostfix()
        {
            if (inLoop || !boostThisCall) return;
            boostThisCall = false;
            inLoop = true;
            try
            {
                object s = fCurrent.GetValue(null);
                if (s == null) return;
                double b = Budget();
                long done = (long)fSteps.GetValue(s) - stepsBefore;
                double callMs = MsSince(callStart);
                int calls = 1;
                // Nur weitermachen, wenn Beyond an seiner Schrittgrenze aufgehoert hat (nicht am Budget, Warten oder Ende)
                // und die Schritte echte Arbeit waren: 2048 Leerschritte in unter 1 ms heissen "wartet auf Assets".
                while (done >= BeyondStepCap && callMs >= done * MinRealStepMs && calls < MaxCallsPerFrame)
                {
                    double remaining = b - MsSince(callStart);
                    if (remaining < 0.25) break;
                    if ((bool)pTerminal.GetValue(fWork.GetValue(s), null) || (bool)pWaiting.GetValue(s, null)) break;
                    long before = (long)fSteps.GetValue(s);
                    long t = Stopwatch.GetTimestamp();
                    mTickWarm.Invoke(null, new object[] { remaining });
                    callMs = MsSince(t);
                    calls++;
                    extraCalls++;
                    done = (long)fSteps.GetValue(s) - before;
                }
                double used = MsSince(callStart);
                if (s != statSession) ResetStats(s);
                boostedFrames++;
                boostedMs += used;
                if (used > maxFrameMs) maxFrameMs = used;
            }
            catch (Exception e)
            {
                Fail(e);
            }
            finally
            {
                inLoop = false;
            }
        }

        static void ResetStats(object s)
        {
            statSession = s;
            boostedFrames = 0;
            extraCalls = 0;
            boostedMs = 0;
            maxFrameMs = 0;
            summarized = false;
        }

        static void Fail(Exception e)
        {
            if (broken) return;
            broken = true;
            Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            log.LogWarning("Fehler, ab jetzt aus (Beyonds Warm-up laeuft normal weiter): " + inner.GetType().Name + ": " + inner.Message);
        }

        void Update()
        {
            if (!ready || Time.unscaledTime < nextLog) return;
            nextLog = Time.unscaledTime + 1f;
            try
            {
                object s = fCurrent.GetValue(null);
                if (s == null) return;
                if (s != statSession) ResetStats(s);
                if (summarized) return;
                double elapsed = (Stopwatch.GetTimestamp() - (long)fStarted.GetValue(s)) / (double)Stopwatch.Frequency;
                bool terminal = (bool)pTerminal.GetValue(fWork.GetValue(s), null);
                if (terminal)
                {
                    summarized = true;
                    Logger.LogInfo("Rift-Warm-up fertig nach " + elapsed.ToString("0.0") + " s. " + boostedFrames +
                                   " Frames mit erhoehtem Budget, im Mittel " +
                                   (boostedFrames > 0 ? boostedMs / boostedFrames : 0).ToString("0.0") + " ms, hoechstens " +
                                   maxFrameMs.ToString("0.0") + " ms, " + extraCalls + " Zusatzaufrufe" +
                                   (broken ? " (wegen eines Fehlers vorzeitig aus)." : "."));
                    return;
                }
                int every = cLogEvery.Value;
                if (every > 0 && elapsed >= 1 && ((int)elapsed / every) != ((int)(elapsed - 1) / every))
                {
                    Logger.LogInfo("Rift-Warm-up nach " + elapsed.ToString("0") + " s: " + pStatus.GetValue(null, null) +
                                   " Schritte " + fSteps.GetValue(s) + ", " + boostedFrames + " Frames mit erhoehtem Budget" +
                                   (playerReady() ? "." : " (Spieler noch nicht im Spiel)."));
                }
            }
            catch (Exception)
            {
                // nur Anzeige, nie das Spiel stoeren
            }
        }
    }
}
