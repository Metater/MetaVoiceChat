#if METAVC_NUCLEUS
using System;
using Nucleus.Managers.Rpc;
using Nucleus.Serializers;
using UnityEngine;

namespace MetaVoiceChat.NetProviders.Nucleus
{
    // Nucleus identifies an RPC by its type name, so no [assembly: NetworkBundle] is needed for this.
    [NetworkType]
    public struct NucleusFrame : IRpc
    {
        // There is probably a better place to set this limitation
        public const float MaxAdditionalLatency = 0.2f;

        public int index;
        public double timestamp;
        public byte additionalLatency;
        // Received data is rented from TrackedArrayPool<byte> and must be returned by the handler
        public ArraySegment<byte> data;

        public float AdditionalLatency => UnpackLatency(additionalLatency);

        public NucleusFrame(int index, double timestamp, float additionalLatency, ArraySegment<byte> data)
        {
            this.index = index;
            this.timestamp = timestamp;
            this.additionalLatency = PackLatency(additionalLatency);
            this.data = data;
        }

        public static byte PackLatency(float additionalLatency)
        {
            additionalLatency = Mathf.Clamp(additionalLatency, 0, MaxAdditionalLatency);
            float t = additionalLatency / MaxAdditionalLatency;
            return (byte)(t * byte.MaxValue);
        }

        public static float UnpackLatency(byte additionalLatency)
        {
            float t = (float)additionalLatency / byte.MaxValue;
            return t * MaxAdditionalLatency;
        }
    }
}
#endif
