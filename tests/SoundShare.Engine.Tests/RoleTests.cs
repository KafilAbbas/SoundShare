using SoundShare.Engine.Spatial;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class OutputRoleInfoTests
{
    [Theory]
    [InlineData("Mirror", OutputRole.Mirror)]
    [InlineData("binauralheadphones", OutputRole.BinauralHeadphones)]
    [InlineData("Sub", OutputRole.Sub)]
    [InlineData("invalid", OutputRole.Mirror)]
    [InlineData("999", OutputRole.Mirror)]
    [InlineData(null, OutputRole.Mirror)]
    public void ParseOrDefault_ReturnsExpectedRole(string? input, OutputRole expected)
    {
        Assert.Equal(expected, OutputRoleInfo.ParseOrDefault(input));
    }

    [Fact]
    public void All_ContainsEveryDefinedRole()
    {
        Assert.Equal(Enum.GetValues<OutputRole>().Length, OutputRoleInfo.All.Count);
    }
}

public sealed class RoleMatrixProcessorTests
{
    [Theory]
    [InlineData(OutputRole.Mirror)]
    [InlineData(OutputRole.BinauralHeadphones)]
    [InlineData(OutputRole.Front)]
    public void ProcessFrame_PassThroughRoles_LeaveSamplesUntouched(OutputRole role)
    {
        var proc = new RoleMatrixProcessor(48000, 2);
        proc.SetRole(role);
        var active = proc.SyncBlock();
        float[] frame = [0.6f, -0.3f];

        proc.ProcessFrame(frame, active);

        Assert.Equal(0.6f, frame[0], 6);
        Assert.Equal(-0.3f, frame[1], 6);
    }

    [Fact]
    public void ProcessFrame_Center_CancelsPureAntiPhaseSignal()
    {
        var proc = new RoleMatrixProcessor(48000, 2);
        proc.SetRole(OutputRole.Center);
        var active = proc.SyncBlock();

        for (var i = 0; i < 200; i++)
        {
            float[] frame = [0.7f, -0.7f];
            proc.ProcessFrame(frame, active);
            Assert.Equal(frame[0], frame[1], 5);
            Assert.Equal(0f, frame[0], 5);
        }
    }

    [Fact]
    public void ProcessFrame_Sub_PassesBassAndAttenuatesMidrange()
    {
        const int rate = 48000;
        var bassProc = new RoleMatrixProcessor(rate, 2);
        bassProc.SetRole(OutputRole.Sub);
        var bassRole = bassProc.SyncBlock();

        var midProc = new RoleMatrixProcessor(rate, 2);
        midProc.SetRole(OutputRole.Sub);
        var midRole = midProc.SyncBlock();

        var bassEnergy = 0.0;
        var midEnergy = 0.0;
        for (var i = 0; i < 4800; i++)
        {
            var b = (float)(0.5 * Math.Sin(2.0 * Math.PI * 50.0 * i / rate));
            float[] bf = [b, b];
            bassProc.ProcessFrame(bf, bassRole);

            var m = (float)(0.5 * Math.Sin(2.0 * Math.PI * 2000.0 * i / rate));
            float[] mf = [m, m];
            midProc.ProcessFrame(mf, midRole);

            if (i >= 2400)
            {
                bassEnergy += bf[0] * bf[0];
                midEnergy += mf[0] * mf[0];
            }
        }

        // 24 dB/oct low-pass at 95 Hz passes 50 Hz strongly and crushes 2 kHz.
        Assert.True(bassEnergy > midEnergy * 1000.0);
    }

    [Fact]
    public void ProcessFrame_Surround_RejectsPureMonoAndPassesAntiPhase()
    {
        const int rate = 48000;
        var procMono = new RoleMatrixProcessor(rate, 2);
        procMono.SetRole(OutputRole.Surround);
        var rMono = procMono.SyncBlock();

        var procSide = new RoleMatrixProcessor(rate, 2);
        procSide.SetRole(OutputRole.Surround);
        var rSide = procSide.SyncBlock();

        var monoEnergy = 0.0;
        var sideEnergy = 0.0;
        for (var i = 0; i < 4000; i++)
        {
            var x = (float)(0.5 * Math.Sin(2.0 * Math.PI * 800.0 * i / rate));
            float[] fm = [x, x];
            procMono.ProcessFrame(fm, rMono);

            float[] fs = [x, -x];
            procSide.ProcessFrame(fs, rSide);

            if (i >= 2000)
            {
                monoEnergy += fm[0] * fm[0];
                sideEnergy += fs[0] * fs[0];
            }
        }

        Assert.True(monoEnergy < 1e-6);
        Assert.True(sideEnergy > 1.0);
    }

    [Fact]
    public void ProcessFrame_Height_AttenuatesBassAndPassesAmbientAir()
    {
        const int rate = 48000;
        var lowProc = new RoleMatrixProcessor(rate, 2);
        lowProc.SetRole(OutputRole.Height);
        var rLow = lowProc.SyncBlock();

        var highProc = new RoleMatrixProcessor(rate, 2);
        highProc.SetRole(OutputRole.Height);
        var rHigh = highProc.SyncBlock();

        var lowEnergy = 0.0;
        var highEnergy = 0.0;
        for (var i = 0; i < 4000; i++)
        {
            var l = (float)(0.5 * Math.Sin(2.0 * Math.PI * 80.0 * i / rate));
            float[] fl = [l, -l];
            lowProc.ProcessFrame(fl, rLow);

            var h = (float)(0.5 * Math.Sin(2.0 * Math.PI * 5000.0 * i / rate));
            float[] fh = [h, -h];
            highProc.ProcessFrame(fh, rHigh);

            if (i >= 2000)
            {
                lowEnergy += fl[0] * fl[0];
                highEnergy += fh[0] * fh[0];
            }
        }

        Assert.True(highEnergy > lowEnergy * 100.0);
    }

    [Fact]
    public void ProcessFrame_LiveRoleSwitching_StaysFinite()
    {
        var proc = new RoleMatrixProcessor(48000, 2);
        OutputRole[] roles = [OutputRole.Sub, OutputRole.Center, OutputRole.Surround, OutputRole.Height, OutputRole.Mirror];

        foreach (var role in roles)
        {
            proc.SetRole(role);
            var active = proc.SyncBlock();
            for (var i = 0; i < 200; i++)
            {
                float[] frame = [i == 10 ? float.NaN : 0.4f, -0.3f];
                proc.ProcessFrame(frame, active);
                Assert.True(float.IsFinite(frame[0]) && float.IsFinite(frame[1]));
            }
        }
    }
}
