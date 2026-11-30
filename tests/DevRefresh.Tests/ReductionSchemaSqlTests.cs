using DevRefresh;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevRefresh.Tests;

public sealed class ReductionSchemaSqlFactAttribute:FactAttribute
{
    public ReductionSchemaSqlFactAttribute()
    {
        if(Environment.GetEnvironmentVariable("DEVREFRESH_TEST_SCHEMA_SQL")!="1")
            Skip="Set DEVREFRESH_TEST_SCHEMA_SQL=1 for an isolated MSSQL reduction compatibility test.";
    }
}

public sealed class ReductionSchemaSqlTests
{
    static FieldShape Link(string column,int type)=>new("Ссылка",column,"System","Default",$"entity({type})");
    static AnalyzedTable Table(string key,string name,string role,ColumnShape[] columns,string[] keys,FieldShape[] fields,string? period=null) =>
        new(key,key,"dbo",name,"Документ",role=="Main"?key:"doc",role,11,true,null,period,null,null,0,fields,columns,keys,2,1,1,2,2);

    [ReductionSchemaSqlFact]
    public async Task UnrelatedColumnChangeAllowsReductionAndOnlyTheCorrectDocumentDependenciesAreDeleted()
    {
        var id=Guid.NewGuid().ToString("N");var database="DevRefreshStage_"+id;
        var settings=new SqlSettings("localhost","windows","","","","",true);
        var sql=new RestoreSql(new SettingsService(null!,new EphemeralDataProtectionProvider()));
        await using var master=await sql.Open(settings);
        await RestoreSql.Execute(master,$"CREATE DATABASE {RestoreSql.Q(database)}");
        try
        {
            await using var connection=await sql.Open(settings,database);
            await RestoreSql.Execute(connection,$"EXEC sys.sp_addextendedproperty @name=N'DevRefresh.Resource',@value={RestoreSql.L(id)}");
            await RestoreSql.Execute(connection,"""
                CREATE TABLE dbo.Docs (_IDRRef binary(16) NOT NULL PRIMARY KEY,_Date datetime2 NOT NULL);
                INSERT dbo.Docs VALUES(CONVERT(binary(16),1),'2020-01-01'),(CONVERT(binary(16),2),'2030-01-01');
                CREATE TABLE dbo.Parts (Id int NOT NULL PRIMARY KEY,_OwnerIDRRef binary(16) NOT NULL);
                INSERT dbo.Parts VALUES(1,CONVERT(binary(16),1)),(2,CONVERT(binary(16),2));
                CREATE TABLE dbo.Changes (_IDRRef binary(16) NOT NULL PRIMARY KEY);
                INSERT dbo.Changes VALUES(CONVERT(binary(16),1)),(CONVERT(binary(16),2));
                CREATE TABLE dbo.Journal (Id int NOT NULL PRIMARY KEY,_DocumentRRef binary(16) NOT NULL,_DocumentTRef binary(4) NOT NULL);
                INSERT dbo.Journal VALUES(1,CONVERT(binary(16),1),CONVERT(binary(4),11)),
                    (2,CONVERT(binary(16),2),CONVERT(binary(4),11)),(3,CONVERT(binary(16),1),CONVERT(binary(4),22));
                CREATE TABLE dbo.OtherParts (Id int NOT NULL PRIMARY KEY,_OwnerIDRRef binary(16) NOT NULL);
                INSERT dbo.OtherParts VALUES(1,CONVERT(binary(16),1)),(2,CONVERT(binary(16),2));
                """);
            ColumnShape key=new("_IDRRef","binary",16,false,false,false),owner=key with{Name="_OwnerIDRRef"},row=new("Id","int",4,false,false,false);
            var doc=Table("doc","Docs","Main",[key,new("_Date","datetime2",8,false,false,false)],["_IDRRef"],
                [Link("_IDRRef",11),new("Дата","_Date","System","Default","datetime")],"_Date");
            var part=Table("part","Parts","Part",[row,owner],["Id"],[Link("_OwnerIDRRef",11)]);
            var changes=Table("changes","Changes","Changes",[key],["_IDRRef"],[Link("_IDRRef",11)]);
            var journal=Table("journal","Journal","Journal",[row,key with{Name="_DocumentRRef"},new("_DocumentTRef","binary",4,false,false,false)],["Id"],[]);
            var other=Table("other","OtherParts","Part",[row,owner],["Id"],[Link("_OwnerIDRRef",22)]) with{RootKey="other"};
            AnalyzedTable[] tables=[doc,part,changes,journal,other];
            var original=new AnalysisData(id,"test","test.bak","Synthetic","1",0,StructureAnalyzer.Signature(tables),tables,[],"");
            await RestoreSql.Execute(connection,"ALTER TABLE dbo.OtherParts ADD Extra int NULL");
            AnalyzedTable[] freshTables=[doc,part,changes,journal,other with{Columns=[..other.Columns,new("Extra","int",4,true,false,false)]}];
            var fresh=original with{ConfigurationVersion="2",SchemaSignature=StructureAnalyzer.Signature(freshTables),Tables=freshTables};
            ReductionRule[] rules=[new("doc","2025-01-01")];
            Assert.NotEqual(original.SchemaSignature,fresh.SchemaSignature);
            Assert.Null(ReductionSchema.Difference(original,fresh,rules));
            var executor=new ReductionExecutor(sql,NullLogger<ReductionExecutor>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"SqlDiagnostics:Enabled","false"}}).Build());
            var result=await executor.Apply(settings,database,fresh,rules,true,_=>{},CancellationToken.None);
            Assert.Equal(4,result.TotalRows);
            Assert.Equal(1,await RestoreSql.Scalar<int>(connection,"SELECT COUNT(*) FROM dbo.Docs WHERE _IDRRef=CONVERT(binary(16),2)"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(connection,"SELECT COUNT(*) FROM dbo.Parts"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(connection,"SELECT COUNT(*) FROM dbo.Changes"));
            Assert.Equal(2,await RestoreSql.Scalar<int>(connection,"SELECT COUNT(*) FROM dbo.Journal"));
            Assert.Equal(2,await RestoreSql.Scalar<int>(connection,"SELECT COUNT(*) FROM dbo.OtherParts"));
        }
        finally{await sql.DropOwned(settings,database,id,CancellationToken.None,registered:true);}
    }
}
