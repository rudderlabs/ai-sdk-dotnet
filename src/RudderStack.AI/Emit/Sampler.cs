using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RudderStack.AI;

/// <summary><see cref="AIOptions.SampleRates"/>: which events are sent. Identical draws in Node, Python and Go.</summary>
internal static class Sampler
{
    /// <summary>
    /// True when <paramref name="eventName"/> is sent; <paramref name="rate"/> is then its rate when below 1, for
    /// <c>sample_rate</c>. Events of one interaction are kept or dropped together; without an ID the draw is random.
    /// </summary>
    internal static bool Keep(string eventName, string? interactionId, out double? rate)
    {
        rate = null;
        if (RudderStackAI.Options.SampleRates is not { } rates || !rates.TryGetValue(eventName, out var r) || r >= 1) return true;
#pragma warning disable CA5394 // Sampling, not security: a fair draw is all it needs.
        var draw = string.IsNullOrEmpty(interactionId) ? Random.Shared.NextDouble() : Bucket(interactionId);
#pragma warning restore CA5394
        if (draw >= r)
        {
            DebugLog.Write($"sampled out {eventName}");
            return false;
        }
        rate = r;
        return true;
    }

    /// <summary>Where an interaction falls in [0, 1): the first 4 bytes of SHA-256 over its ID, big-endian, over 2^32.</summary>
    internal static double Bucket(string interactionId)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(interactionId), hash);
        return BinaryPrimitives.ReadUInt32BigEndian(hash) / 4294967296.0;
    }
}
