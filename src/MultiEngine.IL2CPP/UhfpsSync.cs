using System;
using System.Collections.Generic;
using MultiEngine.Core;
using UHFPS.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// World sync for games built on the UHFPS horror kit (The Gassal and others):
    ///  - doors, drawers, levers, valves (DynamicObject): pose and lock state, from whoever moves them
    ///  - pickups (InteractableItem): taken by one player, gone for everyone
    ///  - levels: clients follow the host into the next level (GameManager.LoadNextLevel)
    /// Works by polling state rather than patching game methods, so a game update that renames internals
    /// degrades to "not synced" instead of crashing.
    /// </summary>
    internal static class UhfpsSync
    {
        public const string DoorEvent = "uhfps.door", ItemEvent = "uhfps.item", LevelEvent = "uhfps.level", SceneEvent = "scene", SyncRequest = "uhfps.syncreq";
        static readonly uint DoorHash = Hash.Fnv1a(DoorEvent), ItemHash = Hash.Fnv1a(ItemEvent), LevelHash = Hash.Fnv1a(LevelEvent),
                             SceneHash = Hash.Fnv1a(SceneEvent), SyncRequestHash = Hash.Fnv1a(SyncRequest);

        const float TickSeconds = 0.05f;   // 20 Hz door updates while someone is moving one
        const float SettleSeconds = 2f;    // let the level finish spawning before taking keys
        const float RemoteQuietSeconds = 1f; // after a remote update, our own easing toward it is not "our" change
        const float AngleEpsilon = 0.5f, PosEpsilon = 0.002f, RotEpsilon = 0.9999f;

        sealed class Door
        {
            public uint Key;
            public DynamicObject D;
            public Transform Target;
            public float Angle;
            public Vector3 Pos;
            public Quaternion Rot;
            public bool Locked;
            public float RemoteUntil;
            public float StartAngle;
            public Vector3 StartPos;
            public Quaternion StartRot;
            public bool StartLocked;
        }

        sealed class Item
        {
            public uint Key;
            public GameObject Go;
            public bool WasActive;
            public bool StartActive;
            public bool RemoteTaken;
        }

        static readonly Dictionary<uint, Door> Doors = new Dictionary<uint, Door>();
        static readonly Dictionary<uint, Item> Items = new Dictionary<uint, Item>();
        static readonly NetWriter W = new NetWriter(64);
        static float _settleAt = -1, _nextTick;
        static bool _ready, _available = true;
        static string _pendingLevel;
        static float _nextMoverTick;

        public static bool FollowHostLevel = true;
        public static readonly Dictionary<byte, string> RemoteScenes = new Dictionary<byte, string>();

        public static void OnSceneChanged()
        {
            Doors.Clear();
            Items.Clear();
            MoverSync.Clear();
            ObjectiveSync.OnSceneChanged();
            _ready = false;
            _settleAt = Time.unscaledTime + SettleSeconds;
        }

        public static void OnSessionEnded()
        {
            RemoteScenes.Clear();
            _pendingLevel = null;
        }

        /// <summary>Tell everyone which scene we are in (and, as host, pull clients along).</summary>
        public static void AnnounceScene(NetSession s)
        {
            if (s == null || !s.IsActive) return;
            var name = SceneManager.GetActiveScene().name;
            W.Reset(); W.WriteString(name);
            s.SendEvent(SceneEvent, 0, W.ToArray());
            if (s.IsHost && PlayerFinder.InGameplay) s.SendEvent(LevelEvent, 0, W.ToArray());
        }

        public static void Tick(NetSession s)
        {
            if (!_available || s == null || !s.IsActive) return;
            try
            {
                if (_pendingLevel != null) TryFollowLevel();
                if (!_ready)
                {
                    if (_settleAt < 0 || Time.unscaledTime < _settleAt || !PlayerFinder.InGameplay) return;
                    Scan();
                    AnnounceScene(s); // now that a player exists, the host's level is worth following
                    if (!s.IsHost) s.SendEvent(SyncRequest); // ask the host for doors/items changed before we got here
                }
                if (Time.unscaledTime < _nextTick) return;
                _nextTick = Time.unscaledTime + TickSeconds;
                TickDoors(s);
                TickItems(s);
                if (Time.unscaledTime >= _nextMoverTick)
                {
                    _nextMoverTick = Time.unscaledTime + 0.1f;
                    var me = PlayerFinder.Find();
                    if (me != null) MoverSync.Tick(s, me.position);
                }
            }
            catch (TypeLoadException) { Disable(); }
            catch (MissingMethodException) { Disable(); }
        }

        public static void OnEvent(NetSession s, in GameEvent ev)
        {
            if (!_available) return;
            try
            {
                if (ev.NameHash == SceneHash) { RemoteScenes[ev.SenderId] = new NetReader(ev.Payload).ReadString(); return; }
                if (ev.NameHash == LevelHash) { if (!s.IsHost && FollowHostLevel) { _pendingLevel = new NetReader(ev.Payload).ReadString(); TryFollowLevel(); } return; }
                if (ev.NameHash == SyncRequestHash) { if (s.IsHost && _ready) SendChangedState(s); return; }
                if (ev.NameHash == ObjectiveSync.EventHash) { ObjectiveSync.Apply(ev.Payload); return; }
                if (!_ready || ev.Payload == null) return;
                if (ev.NameHash == MoverSync.EventHash) { MoverSync.Apply(ev.Payload); return; }
                if (ev.NameHash == DoorHash) ApplyDoor(new NetReader(ev.Payload));
                else if (ev.NameHash == ItemHash) ApplyItem(new NetReader(ev.Payload));
            }
            catch (Exception e)
            {
                MultiEngineIl2CppPlugin.L.LogWarning("UHFPS sync: bad event: " + e.Message);
            }
        }

        static void Disable()
        {
            _available = false;
            MultiEngineIl2CppPlugin.L.LogWarning("UHFPS sync off: this game's UHFPS version differs from the one Multi Engine was built against");
        }

        static void Scan()
        {
            _ready = true;
            foreach (var d in UnityEngine.Object.FindObjectsOfType<DynamicObject>())
            {
                if (d == null) continue;
                var key = WorldIds.KeyOf(d.gameObject);
                if (Doors.ContainsKey(key)) continue;
                var target = d.target != null ? d.target : d.transform;
                var door = new Door { Key = key, D = d, Target = target };
                Read(door, out door.Angle, out door.Pos, out door.Rot, out door.Locked);
                door.StartAngle = door.Angle; door.StartPos = door.Pos; door.StartRot = door.Rot; door.StartLocked = door.Locked;
                Doors[key] = door;
            }
            foreach (var it in UnityEngine.Object.FindObjectsOfType<InteractableItem>())
            {
                if (it == null) continue;
                // UHFPS gives saveable objects a GUID that is identical on every copy of the game: a better key than a path
                string uid = null;
                try { uid = it.UniqueID?.Id; } catch (Exception) { }
                var key = string.IsNullOrEmpty(uid) ? WorldIds.KeyOf(it.gameObject) : Hash.Fnv1a("uid:" + uid);
                if (Items.ContainsKey(key)) continue;
                bool active = it.gameObject.activeInHierarchy;
                Items[key] = new Item { Key = key, Go = it.gameObject, WasActive = active, StartActive = active };
            }
            MultiEngineIl2CppPlugin.L.LogInfo($"UHFPS sync: {Doors.Count} doors/drawers, {Items.Count} pickups in {SceneManager.GetActiveScene().name}");
            try { MoverSync.Scan(PlayerFinder.Find()); }
            catch (Exception e) { MultiEngineIl2CppPlugin.L.LogWarning("Object sync scan failed: " + e.Message); }
        }

        static void Read(Door door, out float angle, out Vector3 pos, out Quaternion rot, out bool locked)
        {
            var d = door.D;
            angle = d.dynamicType == DynamicObject.DynamicType.Openable && d.openable != null ? d.openable.currentAngle : 0f;
            pos = door.Target.localPosition;
            rot = door.Target.localRotation;
            locked = d.isLocked;
        }

        static void TickDoors(NetSession s)
        {
            float now = Time.unscaledTime;
            foreach (var door in Doors.Values)
            {
                if (door.D == null || door.Target == null) continue;
                Read(door, out var angle, out var pos, out var rot, out var locked);
                bool moved = Mathf.Abs(angle - door.Angle) > AngleEpsilon || (pos - door.Pos).sqrMagnitude > PosEpsilon * PosEpsilon
                             || Mathf.Abs(Quaternion.Dot(rot, door.Rot)) < RotEpsilon;
                bool lockChanged = locked != door.Locked;
                if (!moved && !lockChanged) continue;

                bool ours = door.D.IsHolding || now >= door.RemoteUntil;
                door.Angle = angle; door.Pos = pos; door.Rot = rot; door.Locked = locked;
                if (!ours) continue;

                SendDoor(s, door);
            }
        }

        static void SendDoor(NetSession s, Door door)
        {
            W.Reset();
            W.WriteUInt(door.Key);
            W.WriteFloat(door.Angle);
            W.WriteByte((byte)(door.Locked ? 1 : 0));
            W.WriteVec3(new Vec3(door.Pos.x, door.Pos.y, door.Pos.z));
            W.WriteQuatCompressed(new Quat(door.Rot.x, door.Rot.y, door.Rot.z, door.Rot.w));
            s.SendEvent(DoorEvent, 0, W.ToArray());
        }

        static void SendItemTaken(NetSession s, uint key)
        {
            W.Reset();
            W.WriteUInt(key);
            s.SendEvent(ItemEvent, 0, W.ToArray());
        }

        /// <summary>Host: replay every door and pickup that differs from how the level started, for a late joiner.</summary>
        static void SendChangedState(NetSession s)
        {
            int doors = 0, items = 0;
            foreach (var door in Doors.Values)
            {
                if (door.D == null) continue;
                bool changed = Mathf.Abs(door.Angle - door.StartAngle) > AngleEpsilon || door.Locked != door.StartLocked
                               || (door.Pos - door.StartPos).sqrMagnitude > PosEpsilon * PosEpsilon || Mathf.Abs(Quaternion.Dot(door.Rot, door.StartRot)) < RotEpsilon;
                if (changed) { SendDoor(s, door); doors++; }
            }
            foreach (var item in Items.Values)
                if (item.StartActive && !item.WasActive) { SendItemTaken(s, item.Key); items++; }
            MultiEngineIl2CppPlugin.L.LogInfo($"UHFPS sync: sent late joiner {doors} doors, {items} pickups");
            MoverSync.SendChanged(s);
            ObjectiveSync.SendHistory(s);
        }

        static void ApplyDoor(NetReader r)
        {
            uint key = r.ReadUInt();
            float angle = r.ReadFloat();
            bool locked = r.ReadByte() != 0;
            var p = r.ReadVec3();
            var q = r.ReadQuatCompressed();
            if (!Doors.TryGetValue(key, out var door) || door.D == null || door.Target == null) return;
            if (door.D.IsHolding) return; // the local player has hold of it right now; theirs wins locally

            var d = door.D;
            door.RemoteUntil = Time.unscaledTime + RemoteQuietSeconds;
            if (d.isLocked != locked) d.SetLockedStatus(locked);
            bool mouseOpenable = d.dynamicType == DynamicObject.DynamicType.Openable && d.interactType == DynamicObject.InteractType.Mouse && d.openable != null;
            if (mouseOpenable)
            {
                // UHFPS eases currentAngle toward targetAngle every frame and rotates the door from it
                d.openable.targetAngle = angle;
            }
            else
            {
                door.Target.localPosition = new Vector3(p.X, p.Y, p.Z);
                door.Target.localRotation = new Quaternion(q.X, q.Y, q.Z, q.W);
                if (d.openable != null) { d.openable.currentAngle = angle; d.openable.targetAngle = angle; }
            }
            door.Locked = locked;
        }

        static void TickItems(NetSession s)
        {
            foreach (var item in Items.Values)
            {
                bool active = item.Go != null && item.Go.activeInHierarchy;
                if (item.WasActive && !active && !item.RemoteTaken) SendItemTaken(s, item.Key);
                item.WasActive = active;
            }
        }

        static void ApplyItem(NetReader r)
        {
            uint key = r.ReadUInt();
            if (!Items.TryGetValue(key, out var item) || item.Go == null) return;
            item.RemoteTaken = true;
            if (item.Go.activeSelf) item.Go.SetActive(false);
            item.WasActive = false;
        }

        static void TryFollowLevel()
        {
            var level = _pendingLevel;
            if (string.IsNullOrEmpty(level) || SceneManager.GetActiveScene().name == level) { _pendingLevel = null; return; }
            if (!PlayerFinder.InGameplay) return; // still in the main menu: wait until the player starts a game
            var gm = UnityEngine.Object.FindObjectOfType<GameManager>();
            if (gm == null) return;
            _pendingLevel = null;
            MultiEngineIl2CppPlugin.L.LogInfo("Following host to level " + level);
            gm.LoadNextLevel(level);
        }
    }
}
