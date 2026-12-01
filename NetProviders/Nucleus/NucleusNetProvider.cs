#if METAVC_NUCLEUS
using System;
using System.Collections.Generic;
using CodeBoost.Performance;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Systems;
using Nucleus.Managers.Rpc;
using Nucleus.Managers.Transports;
using Nucleus.Systems;
using Nucleus.Transports;
using UnityEngine;

// A possible optimization is to handle all of the networking in one manager class and batch frames with a single timestamp.
// However, this is complex and benefits are negligible.

namespace MetaVoiceChat.NetProviders.Nucleus
{
    // Put this and MetaVc on the root of the player prefab, next to its NetworkSystemObject.
    // Something else on the object (e.g. a NetworkTransform) must declare the network system, and the player's client must be its controller.
    [RequireComponent(typeof(MetaVc))]
    public class NucleusNetProvider : NucleusBehaviour, INetProvider
    {
        #region Singleton
        public static NucleusNetProvider LocalPlayerInstance { get; private set; }
        private readonly static List<NucleusNetProvider> instances = new();
        public static IReadOnlyList<NucleusNetProvider> Instances => instances;
        #endregion

        bool INetProvider.IsLocalPlayerDeafened => LocalPlayerInstance != null && LocalPlayerInstance.MetaVc.isDeafened;

        public MetaVc MetaVc { get; private set; }

        private int _maxDataBytesPerPacket;
        private byte[] _buffer;
        private bool _isStarted;
        private bool _isLocalPlayer;

        protected override void Awake()
        {
            MetaVc = GetComponent<MetaVc>();
            base.Awake();
        }

        protected override void OnSystemLinked()
        {
            UpdateMaxDataBytesPerPacket();
            NetworkSystem.RegisterRpcHandler<NucleusFrame>(ReceiveFrame);
        }

        // Transports can be added after the object links, so this runs again when the server or voice starts.
        private void UpdateMaxDataBytesPerPacket()
        {
            static int GetMaxDataBytesPerPacket(TransportManager transportManager)
            {
                long mtu = uint.MaxValue;
                foreach (var transport in transportManager.Transports)
                {
                    mtu = Math.Min(mtu, (long)transportManager.GetMaximumTransmissionUnit(transport) - transport.DatagramOverheadBytes);
                }

                long bytes = mtu - 64; // Nucleus packet and RPC headers, with some margin
                bytes -= sizeof(int); // Index
                bytes -= sizeof(double); // Timestamp
                bytes -= sizeof(byte); // Additional latency
                bytes -= sizeof(int); // Array length
                return (int)Math.Clamp(bytes, 0, 1275); // 1275 is the largest Opus frame
            }

            _maxDataBytesPerPacket = GetMaxDataBytesPerPacket(CoreManager.TransportManager);

            // The same buffer is used for sending and relaying, a provider never does both.
            // Nucleus serializes when sending and after the handlers return when relaying, so the buffer is free again by the next frame.
            if (_buffer == null || _buffer.Length != _maxDataBytesPerPacket)
            {
                _buffer = new byte[_maxDataBytesPerPacket];
            }
        }

        protected override void OnServerStarted()
        {
            UpdateMaxDataBytesPerPacket();
        }

        protected override void OnClientStarted()
        {
            StartVoice();
        }

        protected override void OnClientStopped()
        {
            StopVoice();
        }

        // The controller can be assigned after the object spawns, so restart if this client gained or lost it.
        protected override void OnControllerChanged(Connection previousControllerConnection, Connection currentControllerConnection)
        {
            if (_isStarted && _isLocalPlayer != IsController(ControllerType.Client))
            {
                StopVoice();
                StartVoice();
            }
        }

        private void StartVoice()
        {
            _isLocalPlayer = IsController(ControllerType.Client);

            #region Singleton
            if (_isLocalPlayer)
            {
                LocalPlayerInstance = this;
            }

            if (!instances.Contains(this))
            {
                instances.Add(this);
            }
            #endregion

            UpdateMaxDataBytesPerPacket();

            // Nucleus can start the client from inside Awake, before MetaVc.Awake has initialized the config
            MetaVc.config.Init();
            MetaVc.StartClient(this, _isLocalPlayer, _maxDataBytesPerPacket);
            _isStarted = true;
        }

        private void StopVoice()
        {
            if (!_isStarted)
            {
                return;
            }

            #region Singleton
            if (LocalPlayerInstance == this)
            {
                LocalPlayerInstance = null;
            }

            if (instances.Contains(this))
            {
                instances.Remove(this);
            }
            #endregion

            MetaVc.StopClient();
            _isStarted = false;
        }

        void INetProvider.RelayFrame(int index, double timestamp, ReadOnlySpan<byte> data)
        {
            // A scene object can be linked before the server's spawn starts its system
            if (NetworkSystem == null || !NetworkSystem.IsStarted)
            {
                return;
            }

            data.CopyTo(_buffer);

            float additionalLatency = Time.deltaTime;
            NucleusFrame frame = new(index, timestamp, additionalLatency, new ArraySegment<byte>(_buffer, 0, data.Length));

            if (IsStarted(Invoker.Server))
            {
                // Host: the server can leave out the controller, which is this player
                NetworkSystem.TrySendRpc(RpcTarget.ObserversExcept(null, isControllerExcluded: true), Channel.Unreliable, frame);
            }
            else
            {
                // Client: the server runs ReceiveFrame first, then relays the frame to the other observers
                NetworkSystem.TrySendRpc(RpcTarget.Observers, Channel.Unreliable, frame);
            }
        }

        // A possible optimization is to use RpcTarget.To and only send filled arrays to clients that are within audible range, and empty arrays to others.
        // Audible range would be determined by the distance between the reciever's position and the sender's audio source position.
        private RpcRelayAction ReceiveFrame(in RpcContext context, NucleusFrame frame)
        {
            var action = RpcRelayAction.Relay;

            try
            {
                if (IsStarted(Invoker.Server) && !context.IsSenderServer)
                {
                    // Only the player's own client may speak for it, even if something else opened the system's RPCs to any client
                    bool isFromController = context.SenderConnection != null && context.SenderConnection.Id == NetworkSystem.ControllerConnectionId;

                    if (context.Disposition == RpcDisposition.Routing || !isFromController || frame.data.Count > _maxDataBytesPerPacket)
                    {
                        action = RpcRelayAction.Cancel;
                    }
                    else
                    {
                        // The received array goes back to the pool below, so relay a copy that uses our own buffer
                        frame.data.AsSpan().CopyTo(_buffer);
                        float additionalLatency = frame.AdditionalLatency + Time.deltaTime;
                        context.Amend(new NucleusFrame(frame.index, frame.timestamp, additionalLatency, new ArraySegment<byte>(_buffer, 0, frame.data.Count)));
                    }
                }

                // A host hears the frame here, before the server's Time.deltaTime is added, so there is nothing to subtract
                if (_isStarted && action == RpcRelayAction.Relay)
                {
                    MetaVc.ReceiveFrame(frame.index, frame.timestamp, frame.AdditionalLatency, frame.data);
                }
            }
            finally
            {
                if (context.IsDeserialized)
                {
                    TrackedArrayPool<byte>.Return(frame.data.Array);
                }
            }

            return action;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            LocalPlayerInstance = null;
            instances.Clear();
        }
    }
}
#endif
