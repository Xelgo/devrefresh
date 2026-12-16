using System.Security.Cryptography;
using System.Text;
using DaJet.Data;
using DaJet.Metadata;
using DaJet.TypeSystem;
using Microsoft.Data.SqlClient;

namespace DevRefresh;

public sealed class StructureAnalyzer(RestoreSql sql)
{
    // Only the catalog and DaJet phase is exclusive. Period statistics use SQL independently.
    private readonly SemaphoreSlim metadataSlot = new(1, 1);

    public async Task<AnalysisData> Analyze(SqlSettings settings,string database,string id,string source,
        string backupName,CancellationToken token,bool includePeriodStatistics=false,bool liveDatabase=false)
    {
        await using var cn=await sql.Open(settings,database,token);
        await metadataSlot.WaitAsync(token);
        (string Name, string Version, int YearOffset, Dictionary<string,AnalyzedTable> Tables) metadata;
        var warnings = new List<string>();
        try
        {
            if(liveDatabase)
                await RestoreSql.Execute(cn,"SET DEADLOCK_PRIORITY LOW; SET LOCK_TIMEOUT 3000;",token);
            metadata=await ReadMetadata(cn,settings,database,liveDatabase,warnings,token);
        }
        finally { metadataSlot.Release(); }

        var known=metadata.Tables;
        var analyzed=known.Values.OrderByDescending(t=>t.UsedMB).ToArray();
        if(includePeriodStatistics)
            await ReadPeriods(cn,analyzed,known,warnings,token);
        return new(id,source,backupName,metadata.Name,metadata.Version,metadata.YearOffset,
            Signature(analyzed),analyzed,[..warnings],DateTimeOffset.UtcNow.ToString("O"));
    }

    private async Task<(string Name, string Version, int YearOffset, Dictionary<string,AnalyzedTable> Tables)>
        ReadMetadata(SqlConnection cn, SqlSettings settings, string database, bool liveDatabase,
            List<string> warnings, CancellationToken token)
    {
        var catalog=await AnalysisCatalog.Load(cn,token);
        var dboTables=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var key in catalog.Columns.Keys)
            if(key.Schema=="dbo")dboTables.TryAdd(key.Table,key.Table);
        var metadataSettings=new SqlConnectionStringBuilder(sql.ConnectionString(settings,database))
            {Pooling=true,MinPoolSize=0,MaxPoolSize=8,ApplicationName="DevRefresh.Metadata"};
        if(liveDatabase)
        {
            metadataSettings.ApplicationName="DevRefresh.DevAnalysis";
            metadataSettings.CommandTimeout=15;
        }
        var connectionString=metadataSettings.ConnectionString;
        using var metadataPool=new MetadataPool(connectionString);
        var provider=await Task.Run(()=>MetadataProvider.Create(DataSourceType.SqlServer,in connectionString),token);
        var configuration=provider.GetConfiguration();
        var known=new Dictionary<string,AnalyzedTable>(StringComparer.OrdinalIgnoreCase);
        foreach(var kind in MetadataNames.GetApplicationObjectNames())
        {
            token.ThrowIfCancellationRequested();
            foreach(var name in provider.GetMetadataNames(kind))
            {
                if(liveDatabase)token.ThrowIfCancellationRequested();
                var logical=$"{kind}.{name}";
                try
                {
                    var entry=provider.GetMetadataEntry(logical);var entity=provider.GetMetadataObject(logical);
                    if(entity is null)continue;
                    Append(entity,logical,logical,kind,"Main",entry?.Code??0,null);
                    var suffixes=kind switch
                    {
                        "РегистрСведений"=>new[]{"СрезПервых","СрезПоследних","Настройки"},
                        "РегистрНакопления"=>new[]{"Итоги","Настройки"},
                        "РегистрБухгалтерии"=>new[]{"ЗначенияСубконто","ИтогиПоСчетам","ИтогиМеждуСчетами","ИтогиПоСубконто1","ИтогиПоСубконто2","ИтогиПоСубконто3","Настройки"},
                        _=>Array.Empty<string>()
                    };
                    if(kind is "Справочник" or "Документ" or "РегистрСведений" or "РегистрНакопления" or "РегистрБухгалтерии")suffixes=[..suffixes,"Изменения"];
                    foreach(var suffix in suffixes)
                    {
                        var child=provider.GetMetadataObject(logical+"."+suffix);
                        if(child is null)continue;
                        var role=suffix=="Изменения"?"Changes":suffix=="Настройки"?"Settings":suffix=="СрезПервых"?"SliceFirst":suffix=="СрезПоследних"?"SliceLast":suffix=="ЗначенияСубконто"?"DimValues":"Totals";
                        Append(child,logical+"."+suffix,logical,kind,role,entry?.Code??0,null);
                    }
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {warnings.Add($"Не удалось разобрать {logical}: {ex.GetType().Name}. Объект недоступен для очистки.");}
            }
        }
        void Append(EntityDefinition entity,string logical,string root,string kind,string role,int code,EntityDefinition? parent)
        {
            if(entity.DbName is null || !dboTables.TryGetValue(entity.DbName,out var physicalName))return;
            var pair=(Schema:"dbo",Table:physicalName);
            var columns=catalog.Columns[pair];var fields=entity.Properties.SelectMany(p=>p.Columns.Select(c=>new FieldShape(p.Name,c.Name,p.Purpose.ToString(),c.Purpose.ToString(),p.Type.ToString()))).ToArray();
            string? date=null;string? parentKey=null;string? parentLink=null;
            if(role=="Main")date=fields.FirstOrDefault(x=>x.Name==(kind=="Документ"?"Дата":"Период") && columns.Any(c=>c.Name==x.Column&&c.SqlType.StartsWith("date",StringComparison.Ordinal)))?.Column;
            if(role=="Part" && parent is not null)
            {
                date=parent.Properties.FirstOrDefault(p=>p.Name=="Дата")?.Columns.FirstOrDefault()?.Name;
                if(date is not null){parentKey=root;parentLink=fields.FirstOrDefault(x=>x.Name=="Ссылка")?.Column;}
            }
            var selectable=kind is "Справочник" or "Документ" or "РегистрСведений" or "РегистрНакопления" or "РегистрБухгалтерии" && role is "Main" or "Part";
            string? reason=null;
            if(!selectable)reason=role is not("Main" or "Part")?"Связанная таблица: выбирается через основной объект.":"Этот тип метаданных не допускает очистку.";
            var keys=catalog.Keys.GetValueOrDefault(pair)??[];
            if(selectable && keys.Length==0){selectable=false;reason="Не найден однозначный ключ строк; очистка недоступна.";}
            if(logical==WorkflowRules.ObjectVersionsRegister)date=null;
            if(fields.Any(f=>!columns.Any(c=>c.Name.Equals(f.Column,StringComparison.OrdinalIgnoreCase)))){selectable=false;reason="Метаданные не совпали с физической структурой.";}
            var size=catalog.Sizes.GetValueOrDefault(pair);
            var table=new AnalyzedTable(logical,logical,pair.Schema,pair.Table,kind,root,role,code,selectable,reason,date,parentKey,parentLink,configuration.YearOffset,fields,columns,keys,size.Rows,size.DataMB,size.UsedMB-size.DataMB,size.UsedMB,size.ReservedMB);
            known[pair.Table]=table;
            if(role=="Main")foreach(var part in entity.Entities)Append(part,logical+"."+part.Name,root,kind,"Part",code,entity);
        }
        foreach(var pair in catalog.Columns.Keys.Where(x=>!known.ContainsKey(x.Table)))
        {
            var size=catalog.Sizes.GetValueOrDefault(pair);
            var journal=pair.Table.StartsWith("_DocumentJournal",StringComparison.OrdinalIgnoreCase);
            known[pair.Table]=new("sql:"+pair.Schema+"."+pair.Table,journal?"Журнал документов":"Служебная / несопоставленная таблица",pair.Schema,pair.Table,journal?"Журнал":"Служебная", "",journal?"Journal":"System",0,false,"Прямая очистка недоступна.",null,null,null,configuration.YearOffset,[],catalog.Columns[pair],catalog.Keys.GetValueOrDefault(pair)??[],size.Rows,size.DataMB,size.UsedMB-size.DataMB,size.UsedMB,size.ReservedMB);
        }
        // Never offer a main register whose auxiliary metadata could not be parsed.
        if(warnings.Count>0)
            foreach(var pair in known.ToArray())if(warnings.Any(w=>w.Contains(pair.Value.RootKey+":",StringComparison.Ordinal)))known[pair.Key]=pair.Value with{CanSelect=false,Reason="Ошибка разбора связанных таблиц объекта."};
        return (configuration.Name,configuration.AppConfigVersion,configuration.YearOffset,known);
    }

    private static async Task ReadPeriods(SqlConnection cn,AnalyzedTable[] analyzed,
        Dictionary<string,AnalyzedTable> known,List<string> warnings,CancellationToken token)
    {
        for(var i=0;i<analyzed.Length;i++)
        {
            var table=analyzed[i];
            if(!table.CanSelect || table.DateColumn is null)continue;
            if(table.Rows==0){analyzed[i]=table with{PeriodDistribution=new(0,[])};continue;}
            try
            {
                var owner=table.DateParentKey is null?table:known.Values.Single(t=>t.Key==table.DateParentKey);
                var prefix=table.DateParentKey is null?"s":"p";
                var emptyYear=1+table.YearOffset;
                if(owner.Columns.Single(c=>c.Name==table.DateColumn).SqlType=="datetime")emptyYear=Math.Max(1753,emptyYear);
                var empty=new DateTime(emptyYear,1,1).ToString("yyyy-MM-ddTHH:mm:ss");
                var value=prefix+"."+RestoreSql.Q(table.DateColumn);
                var year=$"CASE WHEN {value}>{RestoreSql.L(empty)} THEN YEAR({value})-{table.YearOffset} END";
                var month=$"CASE WHEN {value}>{RestoreSql.L(empty)} THEN MONTH({value}) END";
                var scope=string.Concat(owner.Fields.Where(f=>f.Purpose.Contains("UseDataSeparation",StringComparison.Ordinal))
                    .Where(f=>table.Columns.Any(c=>c.Name==f.Column)).Select(f=>$" AND s.{RestoreSql.Q(f.Column)}=p.{RestoreSql.Q(f.Column)}"));
                var join=table.DateParentKey is null?"":$" LEFT JOIN {RestoreSql.Q(owner.Schema)}.{RestoreSql.Q(owner.Table)} p ON s.{RestoreSql.Q(table.ParentLinkColumn!)}=p.[_IDRRef]{scope}";
                var query=$"SELECT {year} AS Y,{month} AS M,COUNT_BIG(*) AS N FROM {RestoreSql.Q(table.Schema)}.{RestoreSql.Q(table.Table)} s{join} GROUP BY {year},{month}";
                await using var cmd=new SqlCommand(query,cn){CommandTimeout=RestoreSql.LongCommandTimeoutSeconds};
                await using var reader=await cmd.ExecuteReaderAsync(token);
                long total=0;var buckets=new List<PeriodBucket>();
                while(await reader.ReadAsync(token))
                {
                    var count=reader.GetInt64(2);total+=count;
                    if(!reader.IsDBNull(0)&&!reader.IsDBNull(1))
                        buckets.Add(new(new DateOnly(reader.GetInt32(0),reader.GetInt32(1),1).ToString("yyyy-MM-dd"),count));
                }
                analyzed[i]=table with{PeriodDistribution=new(total,[..buckets])};
            }
            catch(SqlException ex){warnings.Add($"Статистика дат для {table.LogicalName} недоступна (SQL {ex.Number}); оценка размера будет диапазоном.");}
        }
    }

    public static string Signature(IEnumerable<AnalyzedTable> tables)
    {
        using var hash = SHA256.Create();
        using (var output = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
        using (var writer = new StreamWriter(output, new UTF8Encoding(false), 8192))
        {
            var first = true;
            foreach (var table in tables.OrderBy(t => t.Schema+"."+t.Table, StringComparer.Ordinal))
            foreach (var column in table.Columns)
            {
                if (!first) writer.Write('\n');
                first = false;
                writer.Write(table.Schema);
                writer.Write('.');
                writer.Write(table.Table);
                writer.Write('.');
                writer.Write(column.Name);
                writer.Write('|');
                writer.Write(column.SqlType);
                writer.Write('|');
                writer.Write(column.Length);
                writer.Write('|');
                writer.Write(column.Nullable);
                writer.Write('|');
                writer.Write(column.Identity);
                writer.Write('|');
                writer.Write(column.Computed);
            }
        }
        return Convert.ToHexString(hash.Hash!);
    }
    private sealed class MetadataPool(string connectionString):IDisposable
    {
        public void Dispose(){using var connection=new SqlConnection(connectionString);SqlConnection.ClearPool(connection);}
    }
}
