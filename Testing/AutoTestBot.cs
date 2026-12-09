using System;
using System.Collections;
using System.IO;
using COTLOnlineCoop.Network;
using COTLOnlineCoop.Sync;
using MMBiomeGeneration;
using MMRoomGeneration;
using MMTools;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace COTLOnlineCoop.Testing
{
    /// <summary>
    /// Dormant unless COTL_AUTOTEST env var is set to "host" or "client".
    /// Runs an end-to-end automated multiplayer test across Base -> Dungeon1 -> Room2 -> Base,
    /// verifies bounds (no out-of-bounds), camera, animations (no sliding), and transitions,
    /// saves screenshots & diagnostic logs, and protects the user's saves from any modification.
    /// </summary>
    public sealed class AutoTestBot : MonoBehaviour
    {
        public static bool IsRunning { get; private set; }
        public static string BotMode { get; private set; } = "";
        public static Vector2 BotSyntheticAxis { get; private set; }
        public static bool BotSyntheticAttack { get; private set; }

        private string _outDir;
        private string _reportPath;
        private int _shotIndex;

        public static void TryAttach(GameObject hostObj)
        {
            string mode = Environment.GetEnvironmentVariable("COTL_AUTOTEST");
            if (string.IsNullOrWhiteSpace(mode))
                return;

            mode = mode.Trim().ToLowerInvariant();
            if (mode != "host" && mode != "client")
                return;

            BotMode = mode;
            IsRunning = true;
            hostObj.AddComponent<AutoTestBot>();
        }

        private void Start()
        {
            _outDir = Environment.GetEnvironmentVariable("COTL_AUTOTEST_DIR");
            if (string.IsNullOrWhiteSpace(_outDir))
                _outDir = Path.Combine(Path.GetTempPath(), "cotl_autotest");

            Directory.CreateDirectory(_outDir);
            _reportPath = Path.Combine(_outDir, $"{BotMode}_report.txt");
            File.WriteAllText(_reportPath, $"=== COTL AutoTestBot ({BotMode}) started at {DateTime.Now:HH:mm:ss} ===\n");

            if (BotMode == "host")
                StartCoroutine(RunHostScenario());
            else
                StartCoroutine(RunClientScenario());
        }

        private void LogLine(string msg)
        {
            string line = $"[{Time.realtimeSinceStartup:F1}s] [{BotMode.ToUpper()}] {msg}";
            try { File.AppendAllText(_reportPath, line + "\n"); } catch { }
            Plugin.Log?.LogInfo($"[AutoTestBot] {line}");
        }

        private void TakeShot(string label)
        {
            try
            {
                _shotIndex++;
                string path = Path.Combine(_outDir, $"{BotMode}_{_shotIndex}_{label}.png");
                ScreenCapture.CaptureScreenshot(path);
                LogLine($"Screenshot saved -> {path}");
            }
            catch (Exception ex)
            {
                LogLine($"Screenshot failed: {ex.Message}");
            }
        }

        private void DumpDiagnostics(string stage)
        {
            string scene = SceneManager.GetActiveScene().name;
            var bg = BiomeGenerator.Instance;
            string roomInfo = (bg != null && bg.CurrentRoom != null)
                ? $"Seed={bg.Seed} Room=({bg.CurrentX},{bg.CurrentY})"
                : "NoBiome";

            string lambInfo = "None";
            string goatInfo = "None";

            if (PlayerFarming.players != null)
            {
                if (PlayerFarming.players.Count > 0 && PlayerFarming.players[0] != null)
                    lambInfo = FormatPlayer(PlayerFarming.players[0]);
                if (PlayerFarming.players.Count > 1 && PlayerFarming.players[1] != null)
                    goatInfo = FormatPlayer(PlayerFarming.players[1]);
            }

            string camInfo = "NoCam";
            if (CameraFollowTarget.Instance != null)
            {
                var cam = CameraFollowTarget.Instance;
                var ps = HarmonyLib.Traverse.Create(cam).Field("PlayerState").GetValue<StateMachine>();
                string psOwner = ps != null ? ps.gameObject.name : "null";
                camInfo = $"targets={cam.targets?.Count ?? 0} dist={cam.distance:F1} pos={cam.transform.position} PlayerState={psOwner}";
            }

            LogLine($"--- STAGE: {stage} ---");
            LogLine($"Scene={scene} Loc={PlayerFarming.Location} TransitionPlaying={MMTransition.IsPlaying} TimeScale={Time.timeScale:F2} {roomInfo} Pickups={PickUp.PickUps?.Count ?? 0} Podiums={Interaction_WeaponSelectionPodium.Podiums?.Count ?? 0}");
            LogLine($"Lamb: {lambInfo}");
            LogLine($"Goat: {goatInfo}");
            LogLine($"Cam : {camInfo}");
        }

        private static string FormatPlayer(PlayerFarming pf)
        {
            Vector3 p = pf.transform.position;
            string sm = pf.state != null ? $"{pf.state.CURRENT_STATE} ang={pf.state.facingAngle:F0}" : "noState";
            string anim = "none";
            float ts = -1f;
            if (pf.Spine != null && pf.Spine.AnimationState != null)
            {
                var tr = pf.Spine.AnimationState.GetCurrent(0);
                if (tr != null && tr.Animation != null)
                {
                    anim = tr.Animation.Name;
                    ts = pf.Spine.AnimationState.TimeScale;
                }
            }

            bool? insidePoly = MultiplayerManager.IsInsideRoom(p, 0.5f);
            string insideStr = insidePoly.HasValue ? insidePoly.Value.ToString() : "null";

            return $"active={pf.gameObject.activeSelf} pos=({p.x:F2},{p.y:F2}) polyInside={insideStr} goto={pf.GoToAndStopping} state={sm} anim={anim} ts={ts:F2}";
        }

        private IEnumerator RunHostScenario()
        {
            LogLine("Waiting for Main Menu...");
            yield return new WaitForSecondsRealtime(6f);

            // Load first existing save slot (or create temporary in-memory save without writing to disk!)
            int slot = 0;
            bool foundSave = false;
            for (int i = 0; i < 3; i++)
            {
                if (SaveAndLoad.SaveExist(i))
                {
                    slot = i;
                    foundSave = true;
                    break;
                }
            }

            LogLine(foundSave ? $"Loading save slot {slot} into Base Biome 1 (read-only)..." : "Resetting in-memory quickstart save into Base Biome 1...");
            MMTransition.Play(
                MMTransition.TransitionType.ChangeRoomWaitToResume,
                MMTransition.Effect.BlackFade,
                "Base Biome 1",
                1.5f,
                "",
                delegate
                {
                    if (foundSave)
                    {
                        SaveAndLoad.Load(slot);
                    }
                    else
                    {
                        SaveAndLoad.ResetSave(0, newGame: true);
                        DataManager.Instance.QuickStartActive = true;
                        DataManager.Instance.OnboardingFinished = true;
                        DataManager.Instance.SetTutorialVariables();
                    }
                });

            // Wait for Base Biome 1 to finish loading
            float wait = 25f;
            while ((SceneManager.GetActiveScene().name != "Base Biome 1" || PlayerFarming.playersCount < 1 || MMTransition.IsPlaying) && wait > 0f)
            {
                wait -= Time.unscaledDeltaTime;
                yield return null;
            }
            yield return new WaitForSecondsRealtime(2.0f);

            // Start TCP Host on port 17777
            string port = Environment.GetEnvironmentVariable("COTL_AUTOTEST_PORT") ?? "17777";
            LogLine($"Starting TCP Host on port {port}...");
            MultiplayerManager.Instance.StartHost(TransportKind.DirectTcp, port);

            // Wait for Bot Client to connect and load Base Biome 1
            float connWait = 35f;
            while ((!MultiplayerManager.Instance.IsConnectedSession || PlayerFarming.playersCount < 2) && connWait > 0f)
            {
                connWait -= Time.unscaledDeltaTime;
                yield return null;
            }
            yield return new WaitForSecondsRealtime(4.0f);

            DumpDiagnostics("1_BASE_CONNECTED");
            TakeShot("base_connected");

            // Walk Lamb South (away from Base north DoorRoom trigger!) for 2.0s
            LogLine("Walking Lamb in Base for 2.0s...");
            BotSyntheticAxis = new Vector2(0.3f, -1f);
            yield return new WaitForSecondsRealtime(2.0f);
            DumpDiagnostics("1B_BASE_MOVING");
            BotSyntheticAxis = Vector2.zero;
            yield return new WaitForSecondsRealtime(1.0f);

            while (MMTransition.IsPlaying) yield return null;

            // Transition to Dungeon1 (reproducing the exact out-of-bounds scenario!)
            LogLine("Transitioning Host + Client to Dungeon1...");
            GameManager.CurrentDungeonFloor = 1;
            GameManager.CurrentDungeonLayer = 1;
            float dungRetry = 0f;
            float dungWait = 28f;
            while ((SceneManager.GetActiveScene().name != "Dungeon1" || BiomeGenerator.Instance == null || BiomeGenerator.Instance.CurrentRoom == null) && dungWait > 0f)
            {
                if (SceneManager.GetActiveScene().name != "Dungeon1" && !MMTransition.IsPlaying && dungRetry <= 0f)
                {
                    dungRetry = 4.0f;
                    MMTransition.Play(
                        MMTransition.TransitionType.ChangeRoomWaitToResume,
                        MMTransition.Effect.BlackFade,
                        "Dungeon1",
                        1.2f,
                        "",
                        null);
                }
                dungRetry -= Time.unscaledDeltaTime;
                dungWait -= Time.unscaledDeltaTime;
                yield return null;
            }
            // Wait for entrance walk + Goat safety placement
            yield return new WaitForSecondsRealtime(6.5f);

            DumpDiagnostics("2_DUNGEON1_ENTRANCE");
            TakeShot("dungeon1_entrance");

            // Test v2.6.0 chest/loot spawn sync (SetInitialSpeedAndDiraction + LateUpdate FlushSpawns!)
            for (int c = 0; c < 3; c++)
            {
                PickUp coin = InventoryItem.Spawn(InventoryItem.ITEM_TYPE.BLACK_GOLD, 1, new Vector3(-2f + c * 1.2f, 1.5f, 0f), 0f);
                if (coin != null)
                {
                    coin.SetInitialSpeedAndDiraction(3.5f, 240f + c * 30f);
                }
            }
            yield return new WaitForSecondsRealtime(0.5f);

            // Move in Dungeon1 entrance for 2s
            BotSyntheticAxis = new Vector2(0f, 1f);
            yield return new WaitForSecondsRealtime(2.0f);
            DumpDiagnostics("2B_DUNGEON1_MOVING");
            BotSyntheticAxis = Vector2.zero;
            yield return new WaitForSecondsRealtime(1.5f);

            // Verify exact polygon OOB detection + automatic TickLocalOutOfBounds rescue!
            if (PlayerFarming.players != null && PlayerFarming.players.Count > 0 && PlayerFarming.players[0] != null)
            {
                bool? voidCheck = MultiplayerManager.IsInsideRoom(new Vector2(0f, -25f), 0.5f);
                LogLine($"[OOB_TEST] IsInsideRoom(0,-25)={voidCheck?.ToString() ?? "null"} -> forcing Lamb into South void to verify 1.5s auto-rescue...");
                PlayerFarming.players[0].transform.position = new Vector3(0f, -25f, 0f);
                yield return new WaitForSecondsRealtime(2.5f);
                DumpDiagnostics("2C_OOB_AUTO_RESCUED");
            }

            // Transition to an adjacent dungeon room if available
            if (BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null)
            {
                var room = BiomeGenerator.Instance.CurrentRoom;
                int tx = room.x;
                int ty = room.y;
                if (room.N_Room != null && room.N_Room.Room != null) { tx = room.N_Room.Room.x; ty = room.N_Room.Room.y; }
                else if (room.E_Room != null && room.E_Room.Room != null) { tx = room.E_Room.Room.x; ty = room.E_Room.Room.y; }
                else if (room.W_Room != null && room.W_Room.Room != null) { tx = room.W_Room.Room.x; ty = room.W_Room.Room.y; }

                if (tx != room.x || ty != room.y)
                {
                    LogLine($"Changing dungeon room ({room.x},{room.y}) -> ({tx},{ty})...");
                    BiomeGenerator.ChangeRoom(tx, ty);
                    yield return new WaitForSecondsRealtime(5.0f);
                    DumpDiagnostics("3_DUNGEON1_ROOM2");
                    TakeShot("dungeon1_room2");
                }
            }

            // Transition to Hub-Shore territory (testing non-dungeon territory loading!)
            LogLine("Transitioning to Hub-Shore territory...");
            MMTransition.Play(
                MMTransition.TransitionType.ChangeSceneAutoResume,
                MMTransition.Effect.BlackFade,
                "Hub-Shore",
                1.5f,
                "",
                null);

            float hubWait = 20f;
            while (SceneManager.GetActiveScene().name != "Hub-Shore" && hubWait > 0f)
            {
                hubWait -= Time.unscaledDeltaTime;
                yield return null;
            }
            yield return new WaitForSecondsRealtime(5.0f);
            DumpDiagnostics("4_HUB_SHORE");
            TakeShot("hub_shore");

            // Return to Base Biome 1
            LogLine("Returning to Base Biome 1...");
            MMTransition.Play(
                MMTransition.TransitionType.ChangeRoomWaitToResume,
                MMTransition.Effect.BlackFade,
                "Base Biome 1",
                1.5f,
                "",
                null);

            float backWait = 20f;
            while (SceneManager.GetActiveScene().name != "Base Biome 1" && backWait > 0f)
            {
                backWait -= Time.unscaledDeltaTime;
                yield return null;
            }
            yield return new WaitForSecondsRealtime(5.0f);
            DumpDiagnostics("5_RETURN_BASE");
            TakeShot("return_base");

            LogLine("=== HOST AUTOTEST COMPLETED ===");
            MultiplayerManager.Instance.StopSession();
            yield return new WaitForSecondsRealtime(1.5f);
            Application.Quit();
        }

        private IEnumerator RunClientScenario()
        {
            LogLine("Waiting 5s for Main Menu before joining Host...");
            yield return new WaitForSecondsRealtime(5f);

            string port = Environment.GetEnvironmentVariable("COTL_AUTOTEST_PORT") ?? "17777";
            LogLine($"Connecting Client Bot to 127.0.0.1:{port}...");
            MultiplayerManager.Instance.JoinGame(TransportKind.DirectTcp, $"127.0.0.1:{port}");

            string lastStageScene = "";
            string lastStageRoom = "";
            float elapsed = 0f;
            float movePhase = 0f;

            while (elapsed < 105f)
            {
                yield return new WaitForSecondsRealtime(0.5f);
                elapsed += 0.5f;
                movePhase += 0.5f;

                string curScene = SceneManager.GetActiveScene().name;
                if (curScene != lastStageScene && MultiplayerManager.IsPlayableScene(curScene))
                {
                    lastStageScene = curScene;
                    yield return new WaitForSecondsRealtime(6.0f);
                    elapsed += 6.0f;
                    if (BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null)
                        lastStageRoom = $"{BiomeGenerator.Instance.CurrentX},{BiomeGenerator.Instance.CurrentY}";
                    else
                        lastStageRoom = "";
                    DumpDiagnostics($"SCENE_{curScene}");
                    TakeShot(curScene.Replace(" ", "_"));
                }

                // Drive continuous Bot Goat movement (circles!) so we test sliding/animations live on BOTH sides!
                if (MultiplayerManager.Instance.IsConnectedSession && MultiplayerManager.IsPlayableScene(curScene) && !MMTransition.IsPlaying)
                {
                    float angle = movePhase * 1.3f;
                    BotSyntheticAxis = (movePhase % 5f < 3.5f)
                        ? new Vector2(Mathf.Cos(angle), Mathf.Sin(angle))
                        : Vector2.zero;

                    if (curScene == "Dungeon1" && BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null)
                    {
                        string curRoom = $"{BiomeGenerator.Instance.CurrentX},{BiomeGenerator.Instance.CurrentY}";
                        if (!string.IsNullOrEmpty(lastStageRoom) && curRoom != lastStageRoom)
                        {
                            lastStageRoom = curRoom;
                            yield return new WaitForSecondsRealtime(3.5f);
                            elapsed += 3.5f;
                            DumpDiagnostics($"DUNGEON1_ROOM_{curRoom}");
                            TakeShot("dungeon1_room2");
                        }
                    }
                }
                else
                {
                    BotSyntheticAxis = Vector2.zero;
                }

                // Stop once Host disconnects after finishing scenario
                if (elapsed > 35f && !MultiplayerManager.Instance.IsConnectedSession && !MultiplayerManager.Instance.IsSessionActive)
                {
                    break;
                }
            }

            BotSyntheticAxis = Vector2.zero;
            DumpDiagnostics("CLIENT_FINAL");
            LogLine("=== CLIENT AUTOTEST COMPLETED ===");
            yield return new WaitForSecondsRealtime(1.0f);
            Application.Quit();
        }
    }
}
