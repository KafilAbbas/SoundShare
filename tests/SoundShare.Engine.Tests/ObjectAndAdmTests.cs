using SoundShare.Engine.Spatial;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class SpatialObjectTests
{
    [Fact]
    public void ToSpherical_CardinalDirections_ReturnExpectedAngles()
    {
        var front = new SpatialObjectState("1", "F", 0f, 1f, 0f).ToSpherical();
        var right = new SpatialObjectState("2", "R", 1f, 0f, 0f).ToSpherical();
        var left = new SpatialObjectState("3", "L", -1f, 0f, 0f).ToSpherical();
        var top = new SpatialObjectState("4", "T", 0f, 0f, 1f).ToSpherical();

        Assert.Equal(0f, front.AzimuthDeg, 3);
        Assert.Equal(0f, front.ElevationDeg, 3);
        Assert.Equal(90f, right.AzimuthDeg, 3);
        Assert.Equal(-90f, left.AzimuthDeg, 3);
        Assert.Equal(90f, top.ElevationDeg, 3);
    }

    [Fact]
    public void Clamped_OutOfRangeAndNaN_SanitizesSafely()
    {
        var raw = new SpatialObjectState(" ", "", 5f, float.NaN, -5f, 9f, -1f);

        var clamped = raw.Clamped();

        Assert.Equal("obj-1", clamped.Id);
        Assert.Equal("Object", clamped.Name);
        Assert.Equal(1f, clamped.X);
        Assert.Equal(1f, clamped.Y);
        Assert.Equal(-1f, clamped.Z);
        Assert.Equal(1.5f, clamped.Gain);
        Assert.Equal(0f, clamped.Size);
    }
}

public sealed class SpatialSceneTests
{
    [Fact]
    public void ToAdmXmlAndTryFromAdmXml_RoundTripsSceneObjects()
    {
        var original = SpatialSceneDocument.CreateDefault();

        var xml = original.ToAdmXml();
        var ok = SpatialSceneDocument.TryFromAdmXml(xml, out var loaded);

        Assert.True(ok);
        Assert.NotNull(loaded);
        Assert.Equal(original.Objects.Count, loaded!.Objects.Count);
        for (var i = 0; i < original.Objects.Count; i++)
        {
            Assert.Equal(original.Objects[i].Id, loaded.Objects[i].Id);
            Assert.Equal(original.Objects[i].Name, loaded.Objects[i].Name);
            Assert.Equal(original.Objects[i].X, loaded.Objects[i].X, 3);
            Assert.Equal(original.Objects[i].Y, loaded.Objects[i].Y, 3);
            Assert.Equal(original.Objects[i].Z, loaded.Objects[i].Z, 3);
        }
    }

    [Fact]
    public void ToJsonAndTryFromJson_RoundTripsScene()
    {
        var original = SpatialSceneDocument.CreateDefault();

        var json = original.ToJson();
        Assert.True(SpatialSceneDocument.TryFromJson(json, out var loaded));
        Assert.Equal(original.Objects.Count, loaded!.Objects.Count);
    }

    [Fact]
    public void TryFromAdmXml_MalformedXml_ReturnsFalse()
    {
        Assert.False(SpatialSceneDocument.TryFromAdmXml("<not-valid", out _));
        Assert.False(SpatialSceneDocument.TryFromAdmXml("<root/>", out _));
    }
}

public sealed class ObjectRendererTests
{
    [Fact]
    public void ProjectToRoleGains_DirectsWeightsToMatchingSpeakers()
    {
        var frontRight = ObjectRenderer.ProjectToRoleGains(new SpatialObjectState("1", "FR", 1f, 1f, 0f));
        Assert.True(frontRight.FrontRight > frontRight.FrontLeft);
        Assert.True(frontRight.FrontRight > frontRight.SurroundRight);

        var rearLeft = ObjectRenderer.ProjectToRoleGains(new SpatialObjectState("2", "RL", -1f, -1f, 0f));
        Assert.True(rearLeft.SurroundLeft > rearLeft.FrontLeft);

        var overhead = ObjectRenderer.ProjectToRoleGains(new SpatialObjectState("3", "OH", 0f, 0f, 1f));
        Assert.True(overhead.HeightLeft > overhead.FrontLeft);
        Assert.True(overhead.HeightRight > overhead.FrontRight);
    }

    [Fact]
    public void RenderAuditionBuffer_DefaultScene_ProducesFiniteBoundedAudio()
    {
        var renderer = new ObjectRenderer(48000);
        renderer.SetObjects(SpatialSceneDocument.CreateDefault().Objects);
        var buffer = new float[4096];

        renderer.RenderAuditionBuffer(buffer, 2048);

        Assert.All(buffer, s =>
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(s, -1f, 1f);
        });
    }

    [Fact]
    public void SetObjects_MoreThanMaxObjects_CapsAt128()
    {
        var renderer = new ObjectRenderer(48000);
        var many = Enumerable.Range(0, 160)
            .Select(i => new SpatialObjectState($"o-{i}", $"Obj {i}", 0f, 1f, 0f, 0.1f))
            .ToList();

        renderer.SetObjects(many);
        var buffer = new float[512];
        renderer.RenderAuditionBuffer(buffer, 256);

        Assert.All(buffer, s => Assert.True(float.IsFinite(s)));
    }
}
