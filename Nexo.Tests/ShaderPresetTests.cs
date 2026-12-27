using Nexo.Core.Content;
using Xunit;

namespace Nexo.Tests;

public sealed class ShaderPresetTests
{
    [Fact]
    public void ProfilesResolveForwardReferencesAndUpdateOnlyNamedOptions()
    {
        var profiles = ShaderPreset.Read("\uFEFFprofile.LOW=profile.MINIMUM SHADOW shadowMapResolution=1024 \\\r\n" +
            "  shadowDistance:128.0 # local quality\nprofile.MINIMUM=!AO !SHADOW shadowMapResolution=512 !TAA\n" +
            "profile.POTATO = SHADOW_QUALITY=-1 SSAO_QUALI_DEFINE=2 FXAA_DEFINE=-1\nscreen=<profile> [SHADOWS]");
        Assert.Equal(["LOW", "MINIMUM", "POTATO"], profiles.Select(p => p.Name));
        Assert.Equal("false", profiles[1].Options["SHADOW"]);
        Assert.Equal("-1", profiles[2].Options["SHADOW_QUALITY"]);
        var applied = profiles[0].Apply("# Personal settings\r\nAO=true\r\nSHADOW:false\r\nOTHER=3\r\nAO=true");
        Assert.Equal("# Personal settings\r\nAO=false\r\nSHADOW:true\r\nOTHER=3\r\nAO=false\r\nshadowMapResolution=1024\r\nTAA=false\r\nshadowDistance=128.0", applied);
        Assert.Equal(applied, profiles[0].Apply(applied));
    }

    [Fact]
    public void ProfilesSkipAmbiguousOrUnsafeDeclarationsWithoutDroppingValidSiblings()
    {
        var profiles = ShaderPreset.Read("""
            profile.MISSING=profile.UNKNOWN SKY
            profile.LOOP=profile.LOOP
            profile.A=profile.B A
            profile.B=profile.A B
            profile.C=profile.B C
            profile.DUP=LIGHT
            profile.DUP=!LIGHT
            profile.BAD=profile.DUP
            profile.FILE=path=../data
            profile.PROGRAM=!program.world0/gbuffers_water
            profile.VALID=LIGHT !LIGHT LIGHT:2
            """);
        Assert.Equal("LIGHT=2", Assert.Single(profiles).Apply(""));
        Assert.Empty(ShaderPreset.Read(null));
        Assert.Empty(ShaderPreset.Read("profile.X=A\n" + new string(' ', 524288)));
        Assert.Throws<InvalidDataException>(() => profiles[0].Apply(new string('x', 524287)));
    }
}
