using System.Text.Json;
using DevRefresh;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DevRefresh.Tests;

public sealed class ReductionSchemaTests
{
    static AnalyzedTable Register(string key="selected",string role="Main",string? root=null) =>
        new(key,key,"dbo","_"+key,"РегистрСведений",root??key,role,11,role=="Main",null,"_Period",null,null,0,
            [new("Период","_Period","System","Default","datetime")],
            [new("Id","int",4,false,false,false),new("_Period","datetime2",8,false,false,false)],
            ["Id"],10,1,1,2,2);
    static AnalyzedTable AddColumn(AnalyzedTable table) => table with
        {Columns=[..table.Columns,new("Extra","int",4,true,false,false)]};
    static AnalysisData Analysis(params AnalyzedTable[] tables) => new(Guid.NewGuid().ToString("N"),"test","test.bak",
        "Synthetic","1",0,StructureAnalyzer.Signature(tables),tables,[],"");
    static readonly ReductionRule[] Selected=[new("selected","2025-01-01")];

    static async Task ValidateSavedProfile(AnalysisData original,AnalysisData fresh,ReductionRule[] rules,ReductionRule[]? profileRules=null)
    {
        using var app=new Factory();
        var store=app.Services.GetRequiredService<Store>();
        var settings=new SqlSettings("TEST-SQL","windows","","",app.DirectoryPath,app.DirectoryPath,false);
        var folder=Path.Combine(app.DirectoryPath,"analyses");Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder,original.Id+".json"),JsonSerializer.Serialize(original));
        var profile=new ReductionProfile("test",original.Id,"test.bak","saved",profileRules??rules,"","admin");
        var job=store.CreateJob("shrink-build","admin","test",null,new(settings,"test.bak",profile,rules,true,false));
        await app.Services.GetRequiredService<WorkflowService>().ValidateProfile(job,fresh,CancellationToken.None);
    }

    [Fact]
    public async Task ExistingProfileAcceptsNewVersionAndChangesOutsideTheActualSelection()
    {
        var original=Analysis(Register(),Register("unselected"),Register("settings","Settings","selected"));
        var fresh=Analysis(Register(),AddColumn(Register("unselected")),AddColumn(Register("settings","Settings","selected")),Register("new"))
            with{ConfigurationVersion="2"};
        Assert.NotEqual(original.SchemaSignature,fresh.SchemaSignature);
        await ValidateSavedProfile(original,fresh,Selected,[..Selected,new("unselected","2025-01-01")]);
        await ValidateSavedProfile(original,Analysis(Register()) with{ConfigurationVersion="3"},Selected);
    }

    [Theory]
    [InlineData("column-added")]
    [InlineData("column-removed")]
    [InlineData("column-type")]
    [InlineData("keys")]
    [InlineData("period")]
    [InlineData("mapping")]
    [InlineData("physical-table")]
    [InlineData("missing")]
    public async Task ChangesToASelectedTableRejectTheSavedProfileAndNameTheObject(string change)
    {
        var original=Analysis(Register());var table=Register();
        var changed=change switch
        {
            "column-added"=>AddColumn(table),
            "column-removed"=>table with{Columns=[table.Columns[0]]},
            "column-type"=>table with{Columns=[table.Columns[0] with{SqlType="bigint",Length=8},table.Columns[1]]},
            "keys"=>table with{Keys=["_Period","Id"]},
            "period"=>table with{DateColumn="OtherPeriod"},
            "mapping"=>table with{Fields=[table.Fields[0] with{Purpose="Dimension"}]},
            "physical-table"=>table with{Table="_Renumbered"},
            _=>table
        };
        var fresh=change=="missing"?Analysis():Analysis(changed);
        var error=await Assert.ThrowsAsync<InputException>(()=>ValidateSavedProfile(original,fresh,Selected));
        Assert.Contains("selected",error.Message);
        Assert.Contains("Обновите профиль сокращения",error.Message);
        Assert.Contains("База разработчика не изменена",error.Message);
    }

    [Theory]
    [InlineData("Totals")]
    [InlineData("DimValues")]
    [InlineData("Changes")]
    [InlineData("SliceFirst")]
    [InlineData("SliceLast")]
    public void RegisterAuxiliariesAreCheckedWhileOtherRootsAreIgnored(string role)
    {
        var aux=Register("aux",role,"selected");var unrelated=Register("unrelated",role,"other");
        var original=Analysis(Register(),aux,unrelated);
        Assert.Null(ReductionSchema.Difference(original,Analysis(Register(),aux,AddColumn(unrelated)),Selected));
        Assert.Contains("aux",ReductionSchema.Difference(original,Analysis(Register(),AddColumn(aux),unrelated),Selected)!);
        Assert.Contains("aux",ReductionSchema.Difference(original,Analysis(Register(),unrelated),Selected)!);
        Assert.Contains("aux",ReductionSchema.Difference(Analysis(Register(),unrelated),original,Selected)!);
    }

    [Fact]
    public void ParentUsedForATabularPartPeriodIsAlsoChecked()
    {
        var parent=Register("parent") with{Kind="Документ"};
        var part=Register() with{Kind="Документ",Role="Part",RootKey="parent",DateParentKey="parent",ParentLinkColumn="Id"};
        var original=Analysis(part,parent);
        Assert.Contains("parent",ReductionSchema.Difference(original,Analysis(part,AddColumn(parent)),Selected)!);
        Assert.Contains("parent",ReductionSchema.Difference(original,Analysis(part),Selected)!);
    }

    [Theory]
    [InlineData("Part","_OwnerIDRRef","entity(11)")]
    [InlineData("Changes","_IDRRef","entity(11)")]
    [InlineData("Journal","_DocumentRRef","any")]
    public void DocumentDependenciesUseTheSameLinksAsTheDeletionExecutor(string role,string column,string type)
    {
        var main=Register() with{Kind="Документ",Columns=[new("_IDRRef","binary",16,false,false,false)],DateColumn=null,Fields=[],Keys=["_IDRRef"]};
        var child=Register("child",role,"selected") with{Kind="Документ",DateColumn=null,
            Columns=[new(column,"binary",16,false,false,false)],Fields=[new("Ссылка",column,"System","Default",type)],Rows=0};
        var unrelated=child with{Key="other",LogicalName="other",Table="_Other",RootKey="other",
            Fields=[new("Ссылка",column,"System","Default","entity(22)")]};
        ReductionRule[] rules=[new("selected",null)];
        var original=Analysis(main,child,unrelated);
        Assert.Null(ReductionSchema.Difference(original,Analysis(main,child,AddColumn(unrelated)),rules));
        Assert.Contains("child",ReductionSchema.Difference(original,Analysis(main,AddColumn(child),unrelated),rules)!);
        Assert.Contains("child",ReductionSchema.Difference(Analysis(main,unrelated),original,rules)!);
    }

    [Fact]
    public async Task RowCountsSizesAndColumnOrderDoNotMakeTheProfileStale()
    {
        var table=Register();var original=Analysis(table);
        var fresh=Analysis(table with{Rows=1_000_000,UsedMB=100,Columns=table.Columns.Reverse().ToArray()})
            with{ConfigurationVersion="new",SchemaSignature="different-global-signature"};
        await ValidateSavedProfile(original,fresh,Selected);
        await ValidateSavedProfile(original,Analysis(Register("entirely_new")),[]);
    }

    [Fact]
    public async Task DifferentConfigurationsAndRulesOutsideTheProfileAreStillRejected()
    {
        var original=Analysis(Register(),Register("other"));
        await Assert.ThrowsAsync<InputException>(()=>ValidateSavedProfile(original,original with{Configuration="Different"},Selected));
        await Assert.ThrowsAsync<InputException>(()=>ValidateSavedProfile(original,original,[new("other","2025-01-01")],Selected));
    }
}
