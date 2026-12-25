using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

public sealed class AscendancyAppendValidationTests
{
    [Fact]
    public void ValidateDatPatchJson_AcceptsADetachedAscendancyAppend()
    {
        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson("""
            {"schemaVersion":1,"modId":"asc-mod","tables":{"Ascendancy":{"append":[
              {"key":"AscMod_One","cloneFromId":"Elementalist","fields":{"Name":"One","FlavourText":"","BackgroundImage":"Art/One","Character":null,"ClassNo":0}}
            ]}}}
            """, expectedModId: "asc-mod");

        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Errors.Select(d => $"{d.Code} {d.Message}")));
        Assert.Contains("Ascendancy", DualModPackageValidator.AppendableRegistryTables);
    }

    [Fact]
    public void ValidateDatPatchJson_ReportsAscendancyRuleViolationsAsDat037()
    {
        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson("""
            {"schemaVersion":1,"modId":"asc-mod","tables":{"Ascendancy":{
              "append":[{"key":"AscMod_One","fields":{"Character":3,"ClassNo":1}}],
              "modify":[{"rowIndex":0,"fields":{"Name":"Renamed"}}]
            }}}
            """, expectedModId: "asc-mod");

        Assert.False(report.IsValid);
        string[] messages = report.Errors.Where(d => d.Code == AscendancyAppendRules.DiagnosticCode).Select(d => d.Message).ToArray();
        Assert.Equal(6, messages.Length);
        Assert.Contains(messages, m => m.Contains("append-only", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("cloneFromId or cloneFromRow", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("Character null", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("ClassNo at 0", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("non-empty Name", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("non-empty BackgroundImage", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateDatPatchJson_AcceptsAnAscendancyArtAppend()
    {
        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson("""
            {"schemaVersion":1,"modId":"asc-mod","tables":{"PassiveSkillTreeUIArtAscendancy":{"append":[
              {"key":"AscMod_One","cloneFromId":"Default","fields":{"StartNode":"Art/One/Start","PassiveFrameMask":""}}
            ]}}}
            """, expectedModId: "asc-mod");

        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Errors.Select(d => $"{d.Code} {d.Message}")));
        Assert.Contains("PassiveSkillTreeUIArtAscendancy", DualModPackageValidator.AppendableRegistryTables);
    }

    [Fact]
    public void ValidateDatPatchJson_ReportsAscendancyArtRuleViolationsAsDat039()
    {
        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson("""
            {"schemaVersion":1,"modId":"asc-mod","tables":{"PassiveSkillTreeUIArtAscendancy":{
              "append":[{"key":"AscMod_One","fields":{"Id":"Other","StartNode":""}}],
              "modify":[{"rowIndex":0,"fields":{"StartNode":"Art/Other"}}]
            }}}
            """, expectedModId: "asc-mod");

        Assert.False(report.IsValid);
        string[] messages = report.Errors.Where(d => d.Code == AscendancyArtAppendRules.DiagnosticCode).Select(d => d.Message).ToArray();
        Assert.Equal(4, messages.Length);
        Assert.Contains(messages, m => m.Contains("append-only", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("cloneFromId or cloneFromRow", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("set it to 'AscMod_One'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("must not empty StartNode", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateDatPatchJson_AcceptsAtlasAscendancyNodes()
    {
        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson("""
            {"schemaVersion":1,"modId":"asc-mod","tables":{
              "Ascendancy":{"append":[
                {"key":"AscMod_One","cloneFromId":"Pathfinder","fields":{"Name":"One","FlavourText":"","BackgroundImage":"Art/One"}}
              ]},
              "PassiveSkills":{"append":[
                {"key":"AscMod_One_Start","cloneFromId":"atlas_map_tier_1_3","fields":{"Name":"One","PassiveSkillGraphId":45960,"AscendancyKey":"$ref:Ascendancy:AscMod_One","IsAscendancyStartingNode":true,"Stats":[]}},
                {"key":"AscMod_One_A1","cloneFromId":"atlas_map_tier_1_3","fields":{"Name":"A1","PassiveSkillGraphId":45961,"AscendancyKey":"$ref:Ascendancy:AscMod_One","IsNotable":true,"FlavourText":"Text"}}
              ]}
            }}
            """, expectedModId: "asc-mod");

        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Errors.Select(d => $"{d.Code} {d.Message}")));
    }

    [Fact]
    public void ValidateDatPatchJson_ReportsAtlasAscendancyNodeViolationsAsDat038()
    {
        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson("""
            {"schemaVersion":1,"modId":"asc-mod","tables":{"PassiveSkills":{"append":[
              {"key":"AscMod_One_Start","fields":{"IsKeystone":true,"AscendancyKey":"$ref:Ascendancy:AscMod_One","IsAscendancyStartingNode":true}},
              {"key":"AscMod_Plain","cloneFromId":"atlas_map_tier_1_3","fields":{"PassiveSkillGraphId":45961}}
            ]}}}
            """, expectedModId: "asc-mod");

        Assert.False(report.IsValid);
        Assert.DoesNotContain(report.Errors, d => d.Code == "DAT033");
        string[] messages = report.Errors.Where(d => d.Code == AscendancyNodeAppendRules.DiagnosticCode).Select(d => d.Message).ToArray();
        Assert.Equal(4, messages.Length);
        Assert.Contains(messages, m => m.Contains("cloneFromId or cloneFromRow", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("cannot set IsKeystone", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("must set PassiveSkillGraphId", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'$ref:Ascendancy:<key>'", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateDatPatchJson_StillRefusesOtherPassiveSkillsPatches()
    {
        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson("""
            {"schemaVersion":1,"modId":"node-mod","tables":{"PassiveSkills":{"append":[
              {"key":"node","cloneFromId":"atlas_map_tier_1_3","fields":{"PassiveSkillGraphId":45961,"AscendancyKey":"$lookup:Ascendancy:Pathfinder"}}
            ]}}}
            """, expectedModId: "node-mod");

        Assert.Contains(report.Errors, d => d.Code == "DAT033");
        Assert.DoesNotContain(report.Errors, d => d.Code == AscendancyNodeAppendRules.DiagnosticCode);
    }
}
