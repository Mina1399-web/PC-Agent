using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void V3_anchor_binds_exact_V2_prefix_without_mutating_or_reencoding_it()
    {
        var frames = FreshInstallSuccess();
        var before = frames.Select(x => x.ToArray()).ToArray();
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var active = chain.ActivePolicy!;
        var anchor = PolicyGenerationJournalV3AnchorCodec.EncodeAnchor(frames);
        Assert.True(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(frames, anchor));
        Assert.Equal(anchor, PolicyGenerationJournalV3AnchorCodec.EncodeAnchor(frames));
        for (var i = 0; i < frames.Count; i++) Assert.Equal(before[i], frames[i]);
        var bodyLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(anchor);
        using var doc = JsonDocument.Parse(anchor.AsMemory(4, bodyLength));
        var root = doc.RootElement;
        Assert.Equal(3, root.GetProperty("formatVersion").GetInt32());
        Assert.Equal("EpochAnchor", root.GetProperty("recordKind").GetString());
        Assert.Equal(chain.JournalSequence + 1, root.GetProperty("journalSequence").GetUInt64());
        Assert.Equal(chain.FinalRecordSha256, root.GetProperty("previousRecordSha256").GetString());
        Assert.Equal(active.JournalSequence, root.GetProperty("activeJournalSequence").GetUInt64());
        Assert.Equal(active.RecordSha256, root.GetProperty("activeRecordSha256").GetString());
        Assert.Equal(active.PolicyGeneration, root.GetProperty("effectivePolicyGeneration").GetUInt64());
        Assert.Equal(chain.PolicyGenerationHighWater, root.GetProperty("policyGenerationHighWater").GetUInt64());
        Assert.Equal(active.InstalledIdentity!.ProductCode.ToString("N"), root.GetProperty("productCode").GetString());
        Assert.Equal(active.InstalledIdentity.ServiceBinarySha256, root.GetProperty("serviceBinarySha256").GetString());
        Assert.Equal(active.InstalledIdentity.HelperBinarySha256, root.GetProperty("helperBinarySha256").GetString());
        Assert.Equal(active.CanonicalPolicyPayloadSha256, root.GetProperty("canonicalPolicyPayloadSha256").GetString());
        Assert.Equal(active.ServiceProjectionSha256, root.GetProperty("serviceProjectionSha256").GetString());
        Assert.Equal(active.HelperProjectionSha256, root.GetProperty("helperProjectionSha256").GetString());
        // Existing V2 byte format/decoder remains homogeneous and refuses a V3 epoch.
        Assert.Equal(2, PolicyGenerationJournalV2Codec.DecodeVersionedChain(frames).FormatVersion);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeVersionedChain([..frames, anchor]));
    }

    [Theory]
    [InlineData("formatVersion")]
    [InlineData("previousRecordSha256")]
    [InlineData("activeRecordSha256")]
    [InlineData("activeJournalSequence")]
    [InlineData("effectivePolicyGeneration")]
    [InlineData("policyGenerationHighWater")]
    [InlineData("productCode")]
    [InlineData("serviceBinarySha256")]
    [InlineData("helperBinarySha256")]
    [InlineData("canonicalPolicyPayloadSha256")]
    [InlineData("serviceProjectionSha256")]
    [InlineData("helperProjectionSha256")]
    [InlineData("extra")]
    [InlineData("missing")]
    public void V3_anchor_refuses_rechecksummed_modified_fields(string field)
    {
        var frames = FreshInstallSuccess();
        var anchor = PolicyGenerationJournalV3AnchorCodec.EncodeAnchor(frames);
        var body = Encoding.UTF8.GetString(anchor, 4, (int)BinaryPrimitives.ReadUInt32LittleEndian(anchor));
        using var input = JsonDocument.Parse(body);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var prop in input.RootElement.EnumerateObject())
            {
                if (field == "missing" && prop.NameEquals("productCode")) continue;
                if (prop.NameEquals(field))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number) writer.WriteNumber(prop.Name, prop.Value.GetUInt64() + 1);
                    else writer.WriteString(prop.Name, "altered");
                }
                else prop.WriteTo(writer);
            }
            if (field == "extra") writer.WriteBoolean("extra", true);
            writer.WriteEndObject();
        }
        var changed = ReframeV3Anchor(stream.ToArray());
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(frames, changed));
    }

    [Fact]
    public void V3_anchor_refuses_invalid_empty_pending_reordered_and_distinct_prefixes_and_torn_anchor()
    {
        var frames = FreshInstallSuccess();
        var anchor = PolicyGenerationJournalV3AnchorCodec.EncodeAnchor(frames);
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor([], anchor));
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(frames.AsEnumerable().Reverse().ToArray(), anchor));
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(FreshInstallSuccess(), anchor));
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(frames, anchor.AsSpan(0, anchor.Length - 1)));
        var corrupt = anchor.ToArray(); corrupt[^1] ^= 1;
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(frames, corrupt));
        var pending = FreshInstallSuccess(); AddOrdinaryPair(pending, appendActive: false);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV3AnchorCodec.EncodeAnchor(pending));
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(pending, anchor));
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor([..frames, anchor], anchor));
        AddOrdinaryPair(frames);
        Assert.False(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(frames, anchor));
        Assert.True(PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(frames, PolicyGenerationJournalV3AnchorCodec.EncodeAnchor(frames)));
    }

    private static byte[] ReframeV3Anchor(byte[] body)
    {
        var frame = new byte[4 + body.Length + 32];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));
        SHA256.HashData(body).CopyTo(frame.AsSpan(4 + body.Length));
        return frame;
    }
}
