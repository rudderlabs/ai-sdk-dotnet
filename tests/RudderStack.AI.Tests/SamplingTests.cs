using System.Text.Json.Nodes;
using RudderStack.AI.Testing;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class SamplingTests : IDisposable
{
    private readonly List<string> warnings = [];

    public SamplingTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
        DebugLog.Sink = _ => { };
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    [Theory]
    [MemberData(nameof(FixtureCases))]
    public void Sampling_Fixture(int index)
    {
        var c = FixtureLoader.Load("sampling-v0.1.json").Cases[index].Json;
        var id = c.GetProperty("interaction_id").GetString()!;
        var rate = c.GetProperty("rate").GetDouble();
        RudderStackAI.Configure(o => o.SampleRates = new Dictionary<string, double> { ["ai_llm_response_received"] = rate });

        var kept = Sampler.Keep("ai_llm_response_received", id, out var stamped);

        Assert.Equal(c.GetProperty("hash").GetUInt32() / 4294967296.0, Sampler.Bucket(id));
        Assert.Equal(c.GetProperty("keep").GetBoolean(), kept);
        Assert.Equal(kept && rate < 1 ? rate : null, stamped);
    }

    public static TheoryData<int> FixtureCases()
    {
        var count = FixtureLoader.Load("sampling-v0.1.json").Cases.Count;
        Assert.True(count > 0);
        return new TheoryData<int>(Enumerable.Range(0, count));
    }

    [Fact]
    public void Sampling_KeptEventCarriesSampleRate_DroppedEventNotSent()
    {
        var recorder = new Recorder();
        RudderStackAI.Configure(o =>
        {
            o.Analytics = recorder;
            o.SampleRates = new Dictionary<string, double> { ["ai_llm_response_received"] = 0.75, ["ai_interaction_classified"] = 0.74 };
        });
        const string id = "11111111-1111-4111-8111-111111111111"; // bucket 0.7400...

        Emitter.Emit(Envelope("ai_llm_response_received", id), default);
        Emitter.Emit(Envelope("ai_interaction_classified", id), default);
        Emitter.Emit(Envelope("ai_response_received", id, appRate: 0.5), default);

        var tracks = recorder.Tracks.Select(RecordedTrack.FromWire).ToList();
        Assert.Equal(["ai_llm_response_received", "ai_response_received"], tracks.Select(t => t.Event));
        Assert.Equal(0.75, tracks[0].Properties["sample_rate"]!.GetValue<double>());
        // Not sampled: an app-set sample_rate is not passed off as the SDK's.
        Assert.False(tracks[1].Properties.ContainsKey("sample_rate"));
    }

    [Fact]
    public void Sampling_RateOneKeepsWithoutStamp_RateZeroDropsAll()
    {
        RudderStackAI.Configure(o => o.SampleRates = new Dictionary<string, double> { ["a"] = 1, ["b"] = 0 });

        Assert.True(Sampler.Keep("a", "i1", out var one));
        Assert.Null(one);
        Assert.True(Sampler.Keep("unlisted", "i1", out var unlisted));
        Assert.Null(unlisted);
        Assert.All(Enumerable.Range(0, 200), i => Assert.False(Sampler.Keep("b", i % 2 == 0 ? null : $"i{i}", out _)));
    }

    [Fact]
    public void Sampling_NoInteractionId_DrawsAtRandom()
    {
        RudderStackAI.Configure(o => o.SampleRates = new Dictionary<string, double> { ["a"] = 0.5 });

        var kept = Enumerable.Range(0, 4000).Count(i => Sampler.Keep("a", null, out _));

        Assert.InRange(kept, 1600, 2400);
    }

    private static TrackEnvelope Envelope(string ev, string interactionId, double? appRate = null)
    {
        var properties = new JsonObject { ["interaction_id"] = interactionId };
        if (appRate is { } rate) properties["sample_rate"] = rate;
        return new TrackEnvelope(ev, properties, null, "u1", null, DateTimeOffset.UnixEpoch, "manual", null);
    }
}
