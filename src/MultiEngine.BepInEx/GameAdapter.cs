using System;
using MultiEngine.Core;
using UnityEngine;

namespace MultiEngine.BepInEx
{
    /// <summary>
    /// The game-specific half of Multi Engine. One adapter per supported game, shipped as its own BepInEx plugin
    /// that references MultiEngine.BepInEx. Everything generic (session, transport, avatar and animator sync,
    /// overlay UI) lives in the core plugin; the adapter only answers "where is the player" and wires game events.
    /// </summary>
    public interface IGameAdapter
    {
        /// <summary>Stable id sent in the handshake, e.g. "steam:1234560". Host and clients must agree.</summary>
        string GameId { get; }
        /// <summary>Adapter version. Mismatched versions are refused at join time.</summary>
        string Version { get; }
        /// <summary>Return true if this adapter is for the running game. Several adapters can be installed side by side.</summary>
        bool Matches();
        /// <summary>True once a level is loaded and the player can move (not in menus or loading screens).</summary>
        bool IsGameplayReady();
        Transform FindLocalPlayer();
        /// <summary>Animator to replicate for the local player, or null.</summary>
        Animator FindLocalAnimator(Transform player);
        /// <summary>Build the visual stand-in for another player. No game logic should run on it.</summary>
        GameObject CreateRemotePlayer(PlayerInfo player, Transform localPlayerTemplate);
        /// <summary>Build a proxy for a non-player entity spawned by a peer (host-owned enemies, props). Null to ignore.</summary>
        GameObject CreateRemoteEntity(NetEntity entity);
        /// <summary>Called when a session starts: apply Harmony patches, register event handlers, disable client-side AI.</summary>
        void OnSessionStarted(NetSession session, NetEvents events);
        void OnSessionEnded();
        /// <summary>Per-frame hook for game-specific sync (owned entities, world state).</summary>
        void Tick(NetSession session);
    }

    /// <summary>Sensible defaults so a new adapter only overrides what its game needs.</summary>
    public abstract class GameAdapterBase : IGameAdapter
    {
        public abstract string GameId { get; }
        public virtual string Version => "0.1.0";

        /// <summary>Matches on Application.productName by default.</summary>
        public virtual bool Matches() => string.Equals(Application.productName, ProductName, StringComparison.OrdinalIgnoreCase);
        protected virtual string ProductName => null;

        public virtual bool IsGameplayReady() => FindLocalPlayer() != null;

        /// <summary>Default lookup: an object tagged Player, else the owner of the main camera's CharacterController.</summary>
        public virtual Transform FindLocalPlayer()
        {
            try
            {
                var tagged = GameObject.FindGameObjectWithTag("Player");
                if (tagged != null) return tagged.transform;
            }
            catch (UnityException)
            {
                // tag "Player" not defined in this game
            }
            var cam = Camera.main;
            if (cam == null) return null;
            var cc = cam.GetComponentInParent<CharacterController>();
            if (cc != null) return cc.transform;
            var rb = cam.GetComponentInParent<Rigidbody>();
            return rb != null ? rb.transform : cam.transform.root;
        }

        public virtual Animator FindLocalAnimator(Transform player) => player.GetComponentInChildren<Animator>();

        public virtual GameObject CreateRemotePlayer(PlayerInfo player, Transform localPlayerTemplate) =>
            ProxyFactory.CloneVisual(localPlayerTemplate, $"MultiEngine_Remote_{player.Id}_{player.Name}") ?? ProxyFactory.Capsule(player.Name);

        /// <summary>Default: bind host-driven level objects (see <see cref="SceneReplicator"/>); ignore everything else.</summary>
        public virtual GameObject CreateRemoteEntity(NetEntity entity) =>
            entity.PrefabKey != null && entity.PrefabKey.StartsWith(WorldIds.ScenePrefix) ? SceneReplicator.BindClientProxy(entity) : null;

        public virtual void OnSessionStarted(NetSession session, NetEvents events) { }
        public virtual void OnSessionEnded() { }
        public virtual void Tick(NetSession session) { }
    }

    /// <summary>
    /// Fallback used when no installed adapter matches: syncs player avatars only, nothing else.
    /// Enough to walk around together in most first-person Unity games; puzzles, AI and saves stay local.
    /// </summary>
    public sealed class GenericUnityAdapter : GameAdapterBase
    {
        public override string GameId => "unity:" + Application.productName;
        public override bool Matches() => true;
    }
}
