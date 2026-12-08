using System;
using COTLOnlineCoop.Protocol;
using COTLOnlineCoop.Sync;
using MMBiomeGeneration;
using Rewired;
using Unify.Input;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace COTLOnlineCoop.Input
{
    /// <summary>
    /// Stores the latest network input state for the remote player and provides exact
    /// per-frame edge-triggered Down/Up flags alongside continuous Held and Axis states.
    /// </summary>
    public sealed class RemoteInputState
    {
        private uint _heldMask;
        private uint _queuedDownMask;
        private uint _queuedUpMask;
        private uint _frameDownMask;
        private uint _frameUpMask;
        private uint _lastSeq;

        public float Horizontal { get; private set; }
        public float Vertical { get; private set; }
        public float SecondaryHorizontal { get; private set; }
        public float SecondaryVertical { get; private set; }
        public float UiHorizontal { get; private set; }
        public float UiVertical { get; private set; }
        public bool UsingMouse { get; private set; }
        public Vector2 AimWorldPos { get; private set; }
        public bool HasPlayerPos { get; private set; }
        public Vector2 PlayerPos { get; private set; }
        public float PlayerFacingAngle { get; private set; }
        public int PlayerState { get; private set; }
        public int SceneHash { get; private set; }
        public bool HasRoom { get; private set; }
        public int RoomX { get; private set; }
        public int RoomY { get; private set; }
        public float LastReceivedTime { get; private set; }

        public void ApplyPacket(in InputFramePacket pkt)
        {
            // Opus fix #4: Reject out-of-order unreliable input packets
            if (_lastSeq != 0 && (int)(pkt.Sequence - _lastSeq) <= 0)
                return;
            _lastSeq = pkt.Sequence;

            // Synthesize edge transitions if any button changed state between packets
            uint prevHeld = _heldMask;
            uint newlyPressed = pkt.HeldMask & ~prevHeld;
            uint newlyReleased = prevHeld & ~pkt.HeldMask;

            _heldMask = pkt.HeldMask;
            _queuedDownMask |= pkt.DownMask | newlyPressed;
            _queuedUpMask |= pkt.UpMask | newlyReleased;

            Horizontal = pkt.Horizontal;
            Vertical = pkt.Vertical;
            SecondaryHorizontal = pkt.SecondaryHorizontal;
            SecondaryVertical = pkt.SecondaryVertical;
            UiHorizontal = pkt.UiHorizontal;
            UiVertical = pkt.UiVertical;
            UsingMouse = pkt.UsingMouse;
            AimWorldPos = new Vector2(pkt.AimWorldX, pkt.AimWorldY);
            HasPlayerPos = pkt.HasPlayerPos;
            PlayerPos = new Vector2(pkt.PlayerPosX, pkt.PlayerPosY);
            PlayerFacingAngle = pkt.PlayerFacingAngle;
            PlayerState = pkt.PlayerState;
            SceneHash = pkt.SceneHash;
            HasRoom = pkt.HasRoom;
            RoomX = pkt.RoomX;
            RoomY = pkt.RoomY;
            LastReceivedTime = Time.realtimeSinceStartup;
        }

        /// <summary>
        /// Advances one Unity frame: moves accumulated edge triggers into the current frame slot.
        /// Called at the start of MultiplayerManager.Update().
        /// </summary>
        public void BeginFrame()
        {
            // Safety timeout: if peer stops sending for >1.5s, release stuck inputs
            if (Time.realtimeSinceStartup - LastReceivedTime > 1.5f)
            {
                _heldMask = 0;
                Horizontal = 0f;
                Vertical = 0f;
                SecondaryHorizontal = 0f;
                SecondaryVertical = 0f;
                UiHorizontal = 0f;
                UiVertical = 0f;
            }

            _frameDownMask = _queuedDownMask;
            _frameUpMask = _queuedUpMask;
            _queuedDownMask = 0;
            _queuedUpMask = 0;
        }

        public void Clear()
        {
            _heldMask = 0;
            _queuedDownMask = 0;
            _queuedUpMask = 0;
            _frameDownMask = 0;
            _frameUpMask = 0;
            _lastSeq = 0;
            HasPlayerPos = false;
            Horizontal = Vertical = SecondaryHorizontal = SecondaryVertical = UiHorizontal = UiVertical = 0f;
            UsingMouse = false;
        }

        public bool GetButtonDown(int rewiredActionId)
        {
            if (InputActionMap.TryGetBit(rewiredActionId, out int bit))
                return (_frameDownMask & (1u << bit)) != 0;
            return false;
        }

        public bool GetButtonHeld(int rewiredActionId)
        {
            if (InputActionMap.TryGetBit(rewiredActionId, out int bit))
                return (_heldMask & (1u << bit)) != 0;
            return false;
        }

        public bool GetButtonUp(int rewiredActionId)
        {
            if (InputActionMap.TryGetBit(rewiredActionId, out int bit))
                return (_frameUpMask & (1u << bit)) != 0;
            return false;
        }

        public bool GetAnyButtonDown() => _frameDownMask != 0;
        public bool GetAnyButtonHeld() => _heldMask != 0;

        public float GetAxis(int axisActionId)
        {
            return axisActionId switch
            {
                1 => Horizontal,
                0 => Vertical,
                96 => SecondaryHorizontal,
                97 => SecondaryVertical,
                35 => UiHorizontal,
                34 => UiVertical,
                _ => 0f
            };
        }
    }

    /// <summary>
    /// Captures local Rewired Player 0 inputs every frame and accumulates Down/Up edges
    /// so no 1-frame button tap is lost between network ticks.
    /// </summary>
    public sealed class VirtualInputManager
    {
        public RemoteInputState Remote { get; } = new RemoteInputState();

        private uint _accumDownMask;
        private uint _accumUpMask;
        private uint _latestHeldMask;
        private float _h, _v, _sh, _sv, _uh, _uv;
        private bool _usingMouse;
        private Vector2 _aimWorldPos;
        private uint _sequence;

        /// <summary>
        /// True when local Rewired Player 0 should be used directly for this PlayerFarming instance.
        /// Host -> Lamb (playerID 0). Client -> Goat (playerID 1).
        /// </summary>
        public static bool IsLocalControlledPlayer(PlayerFarming pf)
        {
            var mgr = MultiplayerManager.Instance;
            if (mgr == null || !mgr.IsConnectedSession)
                return true;

            if (pf == null)
                return true;

            if (mgr.Role == NetRole.Host)
                return pf.isLamb || pf.playerID == 0;

            if (mgr.Role == NetRole.Client)
                return !pf.isLamb || pf.playerID == 1;

            return true;
        }

        /// <summary>
        /// True when this PlayerFarming instance should receive remote network inputs.
        /// Host -> Goat (playerID 1). Client -> Lamb (playerID 0).
        /// </summary>
        public static bool IsRemoteControlledPlayer(PlayerFarming pf)
        {
            var mgr = MultiplayerManager.Instance;
            if (mgr == null || !mgr.IsConnectedSession || pf == null)
                return false;

            if (mgr.Role == NetRole.Host)
                return !pf.isLamb || pf.playerID == 1;

            if (mgr.Role == NetRole.Client)
                return pf.isLamb || pf.playerID == 0;

            return false;
        }

        public static Player GetLocalRewiredPlayer()
        {
            if (!ReInput.isReady)
                return null;
            return RewiredInputManager.GetPlayer(0);
        }

        /// <summary>
        /// Samples local Rewired Player 0 every Unity frame.
        /// </summary>
        public void CaptureLocalFrame(bool blockForOverlay)
        {
            if (blockForOverlay)
            {
                _latestHeldMask = 0;
                _h = _v = _sh = _sv = _uh = _uv = 0f;
                return;
            }

            Player p0 = GetLocalRewiredPlayer();
            if (p0 == null)
                return;

            uint held = 0;
            uint down = 0;
            uint up = 0;

            int[] buttons = InputActionMap.TrackedButtons;
            for (int i = 0; i < buttons.Length; i++)
            {
                int actionId = buttons[i];
                uint bit = 1u << i;
                if (p0.GetButton(actionId)) held |= bit;
                if (p0.GetButtonDown(actionId)) down |= bit;
                if (p0.GetButtonUp(actionId)) up |= bit;
            }

            _latestHeldMask = held;
            _accumDownMask |= down;
            _accumUpMask |= up;

            _h = p0.GetAxis(1);
            _v = p0.GetAxis(0);
            if (Testing.AutoTestBot.IsRunning)
            {
                _h = Testing.AutoTestBot.BotSyntheticAxis.x;
                _v = Testing.AutoTestBot.BotSyntheticAxis.y;
            }
            _sh = p0.GetAxis(96);
            _sv = p0.GetAxis(97);
            _uh = p0.GetAxis(35);
            _uv = p0.GetAxis(34);

            Controller last = p0.controllers.GetLastActiveController();
            _usingMouse = last == null || last.type == ControllerType.Keyboard || last.type == ControllerType.Mouse;

            if (_usingMouse)
            {
                Camera cam = GetGameplayCamera();
                if (cam != null)
                {
                    Vector2 screenPos = p0.controllers.Mouse != null
                        ? p0.controllers.Mouse.screenPosition
                        : (Vector2)UnityEngine.Input.mousePosition;

                    Ray ray = cam.ScreenPointToRay(screenPos);
                    Plane ground = new Plane(Vector3.forward, Vector3.zero);
                    if (ground.Raycast(ray, out float enter))
                    {
                        Vector3 hit = ray.GetPoint(enter);
                        _aimWorldPos = new Vector2(hit.x, hit.y);
                    }
                }
            }
        }

        public InputFramePacket ConsumeLocalPacket()
        {
            bool hasPos = false;
            float px = 0f, py = 0f, facing = 0f;
            int pState = 0;
            var mgr = MultiplayerManager.Instance;
            if (mgr != null && PlayerFarming.players != null)
            {
                int localIdx = mgr.Role == NetRole.Client ? 1 : 0;
                if (localIdx < PlayerFarming.players.Count && PlayerFarming.players[localIdx] != null && PlayerFarming.players[localIdx].gameObject.activeInHierarchy)
                {
                    PlayerFarming localPf = PlayerFarming.players[localIdx];
                    Vector3 p = localPf.transform.position;
                    hasPos = true;
                    px = p.x;
                    py = p.y;
                    if (localPf.state != null)
                    {
                        facing = localPf.state.facingAngle;
                        pState = (int)localPf.state.CURRENT_STATE;
                    }
                }
            }

            string curScene = SceneManager.GetActiveScene().name ?? "";
            bool hasRoom = BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null;
            int roomX = hasRoom ? BiomeGenerator.Instance.CurrentX : 0;
            int roomY = hasRoom ? BiomeGenerator.Instance.CurrentY : 0;

            var pkt = new InputFramePacket
            {
                Sequence = ++_sequence,
                HeldMask = _latestHeldMask,
                DownMask = _accumDownMask,
                UpMask = _accumUpMask,
                Horizontal = _h,
                Vertical = _v,
                SecondaryHorizontal = _sh,
                SecondaryVertical = _sv,
                UiHorizontal = _uh,
                UiVertical = _uv,
                UsingMouse = _usingMouse,
                AimWorldX = _aimWorldPos.x,
                AimWorldY = _aimWorldPos.y,
                HasPlayerPos = hasPos,
                PlayerPosX = px,
                PlayerPosY = py,
                PlayerFacingAngle = facing,
                PlayerState = pState,
                SceneHash = curScene.GetHashCode(),
                HasRoom = hasRoom,
                RoomX = roomX,
                RoomY = roomY
            };
            _accumDownMask = 0;
            _accumUpMask = 0;
            return pkt;
        }

        public bool HasPendingEdge => _accumDownMask != 0 || _accumUpMask != 0;

        public Vector2 GetRemoteAimScreenPosition(PlayerFarming remotePlayer = null)
        {
            Camera cam = GetGameplayCamera();
            if (cam == null)
                return new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);

            Vector3 world = new Vector3(Remote.AimWorldPos.x, Remote.AimWorldPos.y, 0f);
            Vector3 screen = cam.WorldToScreenPoint(world);

            // Prevent 180-degree aim inversion if remote player is off-screen behind the independent camera frustum
            if (screen.z < 0.01f && remotePlayer != null)
            {
                Vector3 playerScreen = cam.WorldToScreenPoint(remotePlayer.transform.position);
                Vector2 worldDelta = new Vector2(Remote.AimWorldPos.x - remotePlayer.transform.position.x,
                                                 Remote.AimWorldPos.y - remotePlayer.transform.position.y);
                return new Vector2(playerScreen.x + worldDelta.x * 50f, playerScreen.y + worldDelta.y * 50f);
            }

            return new Vector2(screen.x, screen.y);
        }

        public static Camera GetGameplayCamera()
        {
            if (CameraFollowTarget.Instance != null)
            {
                var c = CameraFollowTarget.Instance.GetComponent<Camera>();
                if (c != null) return c;
            }
            return Camera.main;
        }
    }
}
