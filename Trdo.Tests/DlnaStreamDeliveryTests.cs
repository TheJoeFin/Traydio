using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Trdo.Services.Playback;

namespace Trdo.Tests;

/// <summary>
/// Covers how a station is delivered to a DLNA renderer: which modes are tried and in what order,
/// how the per-device choice is stored, and the ICY-metadata stripping the relay depends on.
/// </summary>
[TestClass]
public sealed class DlnaStreamDeliveryTests
{
    [TestMethod]
    public void Plan_Auto_TriesLearnedModeFirstThenTheRest()
    {
        IReadOnlyList<DlnaStreamMode> plan = DlnaStreamModePolicy.Plan(DlnaStreamMode.Auto, DlnaStreamMode.Relay, isHls: false, transcodeAvailable: true);

        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Relay, DlnaStreamMode.Direct, DlnaStreamMode.Transcode },
            plan.ToArray());
    }

    [TestMethod]
    public void Plan_AutoWithNothingLearned_GoesDirectRelayTranscode()
    {
        IReadOnlyList<DlnaStreamMode> plan = DlnaStreamModePolicy.Plan(DlnaStreamMode.Auto, null, isHls: false, transcodeAvailable: true);

        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Direct, DlnaStreamMode.Relay, DlnaStreamMode.Transcode },
            plan.ToArray());
    }

    [TestMethod]
    public void Plan_ExplicitChoice_IsTheOnlyModeTried()
    {
        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Direct },
            DlnaStreamModePolicy.Plan(DlnaStreamMode.Direct, DlnaStreamMode.Relay, false, true).ToArray());
        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Transcode },
            DlnaStreamModePolicy.Plan(DlnaStreamMode.Transcode, null, false, true).ToArray());
    }

    [TestMethod]
    public void Plan_Hls_CannotBeRelayed()
    {
        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Direct, DlnaStreamMode.Transcode },
            DlnaStreamModePolicy.Plan(DlnaStreamMode.Auto, null, isHls: true, transcodeAvailable: true).ToArray());
        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Transcode },
            DlnaStreamModePolicy.Plan(DlnaStreamMode.Relay, null, isHls: true, transcodeAvailable: true).ToArray());
    }

    [TestMethod]
    public void Plan_WithoutLibVlc_NeverTranscodesAndIsNeverEmpty()
    {
        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Direct, DlnaStreamMode.Relay },
            DlnaStreamModePolicy.Plan(DlnaStreamMode.Auto, null, false, transcodeAvailable: false).ToArray());
        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Direct },
            DlnaStreamModePolicy.Plan(DlnaStreamMode.Transcode, null, false, transcodeAvailable: false).ToArray());
        CollectionAssert.AreEqual(
            new[] { DlnaStreamMode.Direct },
            DlnaStreamModePolicy.Plan(DlnaStreamMode.Relay, null, isHls: true, transcodeAvailable: false).ToArray());
    }

    [TestMethod]
    public void Plan_AutoLearnedIsAuto_IsIgnored()
    {
        IReadOnlyList<DlnaStreamMode> plan = DlnaStreamModePolicy.Plan(DlnaStreamMode.Auto, DlnaStreamMode.Auto, false, true);

        Assert.AreEqual(3, plan.Count);
        Assert.IsFalse(plan.Contains(DlnaStreamMode.Auto));
    }

    [TestMethod]
    public void StartTimeout_IsShorterWhenAFallbackRemains()
    {
        Assert.IsTrue(DlnaStreamModePolicy.StartTimeout(isLastAttempt: false) < DlnaStreamModePolicy.StartTimeout(isLastAttempt: true));
        Assert.IsTrue(DlnaStreamModePolicy.ShouldTryNext(0, 3));
        Assert.IsFalse(DlnaStreamModePolicy.ShouldTryNext(2, 3));
    }

    [TestMethod]
    public void ModeMap_RoundTripsAndDropsAuto()
    {
        string raw = DlnaStreamModeMap.With(null, "udn-1", DlnaStreamMode.Relay, dropAuto: true);
        raw = DlnaStreamModeMap.With(raw, "udn-2", DlnaStreamMode.Transcode, dropAuto: true);

        Assert.AreEqual(DlnaStreamMode.Relay, DlnaStreamModeMap.Get(raw, "UDN-1"));
        Assert.AreEqual(DlnaStreamMode.Transcode, DlnaStreamModeMap.Get(raw, "udn-2"));
        Assert.IsNull(DlnaStreamModeMap.Get(raw, "udn-3"));

        raw = DlnaStreamModeMap.With(raw, "udn-1", DlnaStreamMode.Auto, dropAuto: true);
        Assert.IsNull(DlnaStreamModeMap.Get(raw, "udn-1"));
        Assert.AreEqual(DlnaStreamMode.Transcode, DlnaStreamModeMap.Get(raw, "udn-2"));
    }

    [TestMethod]
    public void ModeMap_KeepsAutoWhenAsked_AndIgnoresJunkAndUnstorableKeys()
    {
        string raw = DlnaStreamModeMap.With(null, "udn-1", DlnaStreamMode.Auto, dropAuto: false);
        Assert.AreEqual(DlnaStreamMode.Auto, DlnaStreamModeMap.Get(raw, "udn-1"));

        Assert.AreEqual(string.Empty, DlnaStreamModeMap.With(null, "bad;key", DlnaStreamMode.Relay, true));
        Assert.AreEqual(string.Empty, DlnaStreamModeMap.With(null, "bad=key", DlnaStreamMode.Relay, true));

        Dictionary<string, DlnaStreamMode> parsed = DlnaStreamModeMap.Parse("a=Relay;;b=Nonsense;=Direct;c;d=99;e=transcode");
        Assert.AreEqual(2, parsed.Count);
        Assert.AreEqual(DlnaStreamMode.Relay, parsed["a"]);
        Assert.AreEqual(DlnaStreamMode.Transcode, parsed["e"]);
    }

    private static byte[] Interleave(int metaInt, int blocks, params string?[] metadata)
    {
        using MemoryStream stream = new();
        for (int i = 0; i < blocks; i++)
        {
            stream.Write(Enumerable.Repeat((byte)(i + 1), metaInt).ToArray());
            string? text = i < metadata.Length ? metadata[i] : null;
            if (text is null)
            {
                stream.WriteByte(0);
                continue;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            int length = (bytes.Length + 15) / 16;
            stream.WriteByte((byte)length);
            stream.Write(bytes);
            stream.Write(new byte[length * 16 - bytes.Length]);
        }

        return stream.ToArray();
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, int chunk)
    {
        using MemoryStream output = new();
        byte[] buffer = new byte[chunk];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    [TestMethod]
    public async Task IcyStream_RemovesMetadataAndReportsTitlesOnce()
    {
        byte[] source = Interleave(32, 4, "StreamTitle='Artist - Song';", "StreamTitle='Artist - Song';", null, "StreamTitle='Next - One';");
        using IcyMetadataStrippingStream stream = new(new MemoryStream(source), 32);
        List<string> titles = [];
        stream.TitleChanged += titles.Add;

        // A small read size makes sure the stripping holds across read boundaries.
        byte[] audio = await ReadAllAsync(stream, chunk: 7);

        Assert.AreEqual(128, audio.Length);
        for (int i = 0; i < 4; i++)
        {
            Assert.IsTrue(audio.Skip(i * 32).Take(32).All(b => b == i + 1), $"audio block {i} was corrupted");
        }

        CollectionAssert.AreEqual(new[] { "Artist - Song", "Next - One" }, titles);
    }

    [TestMethod]
    public async Task IcyStream_WithoutMetaInt_PassesBytesThrough()
    {
        byte[] source = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
        using IcyMetadataStrippingStream stream = new(new MemoryStream(source), 0);

        CollectionAssert.AreEqual(source, await ReadAllAsync(stream, 64));
    }

    [TestMethod]
    public async Task IcyStream_EndingInsideAMetadataBlock_EndsCleanly()
    {
        byte[] whole = Interleave(16, 2, "StreamTitle='Cut Off';", null);
        byte[] truncated = whole[..(16 + 1 + 8)]; // audio, then half of a metadata block
        using IcyMetadataStrippingStream stream = new(new MemoryStream(truncated), 16);

        byte[] audio = await ReadAllAsync(stream, 100);

        Assert.AreEqual(16, audio.Length);
    }

    [TestMethod]
    public void ParseTitle_HandlesApostrophesPaddingEscapesAndEmptyTitles()
    {
        Assert.AreEqual("Guns N' Roses - Don't Cry", IcyMetadataStrippingStream.ParseTitle(
            Encoding.UTF8.GetBytes("StreamTitle='Guns N' Roses - Don't Cry';StreamUrl='';\0\0\0")));
        Assert.AreEqual("A - B", IcyMetadataStrippingStream.ParseTitle(Encoding.UTF8.GetBytes("StreamTitle='A - B'")));
        Assert.IsNull(IcyMetadataStrippingStream.ParseTitle(Encoding.UTF8.GetBytes("StreamTitle='';")));
        Assert.IsNull(IcyMetadataStrippingStream.ParseTitle(Encoding.UTF8.GetBytes("StreamUrl='x';")));
        Assert.IsNull(IcyMetadataStrippingStream.ParseTitle(new byte[16]));
    }
}
