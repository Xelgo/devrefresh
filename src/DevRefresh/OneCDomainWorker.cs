using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace DevRefresh;

internal sealed record OneCWorkerRequest(
    string JobId, string Database, string ConnectionString, OneCSettings Settings, string[] Domains,
    // Preserve compatibility with the protected journal from the previous worker.
    [property: System.Text.Json.Serialization.JsonPropertyName("ProcessorPath")] string LogPath,
    string? AccessCode = null, string[]? DevPools = null)
{
    public bool HasValidDatabase() => Rules.ParseDatabaseWithPools(Database,DevPools) is not null ||
        Database==DevCreation.StageName(JobId) && Guid.TryParseExact(AccessCode,"N",out _);
}

internal static class OneCDomainWorker
{
    internal const int DelaySeconds = 15;
    private const string Ready = "DevRefresh:READY";
    private const string Success = "DevRefresh:OK=";
    private const string Error = "DevRefresh:ERROR=";

    internal static ProcessStartInfo ClientStart(OneCWorkerRequest request)
    {
        var start = new ProcessStartInfo(Path.Combine(request.Settings.PlatformDirectory, "1cv8.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = request.Settings.PlatformDirectory
        };
        string[] arguments = [
            "ENTERPRISE", "/S", request.Settings.ClusterAddress + "\\" + request.Database,
            "/RunModeManagedApplication", "/WA-", "/DisableStartupDialogs", "/DisableStartupMessages",
            "/C", "DevRefresh.ChangeDomain=" + string.Join('|', request.Domains),
            "/Out", request.LogPath
        ];
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (request.AccessCode is not null)
        {
            start.ArgumentList.Add("/UC");
            start.ArgumentList.Add(request.AccessCode);
        }
        return start;
    }

    public static async Task<int[]> Execute(OneCWorkerRequest request, Action<string> progress, CancellationToken token,
        Action<string>? log = null)
    {
        var connection = new SqlConnectionStringBuilder(request.ConnectionString) { InitialCatalog = request.Database, Pooling = false };
        await using var db = new SqlConnection(connection.ConnectionString);
        await db.OpenAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(request.Settings.TimeoutSeconds + DelaySeconds));
        using var client = new Process { StartInfo = ClientStart(request) };
        var path = request.LogPath;
        if (File.Exists(path)) throw new InputException("Уже существует файл результата запуска 1С.");
        var stage = "ожидание DevRefresh:READY";
        var started = false;
        try
        {
            log?.Invoke("Сохранение списка пользователей 1С.");
            var count = await OneCUserSnapshot.SaveAndClear(db, request.JobId, deadline.Token);
            log?.Invoke($"Сохранено пользователей: {count}. Список временно очищен.");
            try { started = client.Start(); }
            catch (Win32Exception e) { throw new InputException("Не удалось запустить 1cv8.exe. " + e.Message); }
            if (!started) throw new InputException("Не удалось запустить 1cv8.exe.");
            log?.Invoke($"Клиент запущен, PID {client.Id}. Ожидание {Ready}.");
            var pid = Path.ChangeExtension(path, "pid");
            var identity = new OneCWorkerProcess(client.Id, client.StartTime.ToUniversalTime());
            File.WriteAllText(pid + ".tmp", JsonSerializer.Serialize(identity));
            File.Move(pid + ".tmp", pid);

            while (true)
            {
                var messages = ReadLog(request);
                ThrowIfError(messages);
                if (client.HasExited)
                {
                    log?.Invoke($"Клиент завершился, код {client.ExitCode}. READY в журнале: {messages.Contains(Ready)}.");
                    throw Failure(request, "Клиент 1С завершился до возврата пользователей.");
                }
                if (messages.Contains(Ready)) break;
                await Task.Delay(150, deadline.Token);
            }

            log?.Invoke(Ready);
            stage = "возврат пользователей";
            progress("Операции после восстановления · Возврат пользователей 1С");
            await OneCUserSnapshot.Restore(db, request.JobId, deadline.Token);
            log?.Invoke("Возврат пользователей завершён.");
            stage = "подмена домена и закрытие клиента";
            progress("Операции после восстановления · Подмена домена через 1С");
            await client.WaitForExitAsync(deadline.Token);
            log?.Invoke($"Клиент завершился, код {client.ExitCode}.");
            if (client.ExitCode != 0)
                throw Failure(request, $"Клиент 1С завершился с кодом {client.ExitCode}.");
            var written = ParseResult(ReadLog(request), request.Domains.Length, count);
            log?.Invoke($"{Success}{count}|{string.Join('|', written)}");
            await OneCUserSnapshot.Remove(db, request.JobId, deadline.Token);
            return written;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            var hint = stage == "ожидание DevRefresh:READY"
                ? " Проверьте наличие расширения DevRefreshDomain в восстановленной ИБ, лицензию и стартовые диалоги."
                : "";
            throw Failure(request, $"Превышен таймаут 1С, этап «{stage}»." + hint);
        }
        finally
        {
            if (started && !client.HasExited)
            {
                log?.Invoke("Принудительная остановка запущенного клиента 1С.");
                client.Kill(entireProcessTree: true);
                if (!client.WaitForExit(10000)) throw new InputException("Не удалось завершить клиент 1С.");
            }
        }
    }

    internal static int[] ParseResult(string[] messages, int domainCount, int userCount)
    {
        ThrowIfError(messages);
        var results = messages.Where(line => line.StartsWith(Success, StringComparison.Ordinal)).ToArray();
        if (results.Length != 1 || messages.Count(line => line == Ready) != 1 ||
            Array.IndexOf(messages, Ready) > Array.IndexOf(messages, results[0]))
            throw new InputException("Расширение DevRefreshDomain не подтвердило подмену домена.");
        var entries = results[0][Success.Length..].Split('|');
        if (entries.Length != domainCount + 1 || entries[0] != userCount.ToString(CultureInfo.InvariantCulture))
            throw new InputException("Число пользователей в 1С после возврата отличается от сохранённого или результат неполный.");
        var counts = new int[domainCount];
        for (int i = 0; i < entries.Length - 1; i++)
        {
            if (!int.TryParse(entries[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out counts[i]) || counts[i] > userCount)
                throw new InputException("Расширение 1С вернуло некорректное число пользователей.");
        }
        return counts;
    }

    private static void ThrowIfError(string[] messages)
    {
        var error = messages.FirstOrDefault(line => line.StartsWith(Error, StringComparison.Ordinal));
        if (error is not null) throw new InputException("Ошибка расширения 1С. " + error[Error.Length..]);
    }

    private static string[] ReadLog(OneCWorkerRequest request)
    {
        var path = request.LogPath;
        if (!File.Exists(path)) return [];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (file.Length > 1024 * 1024) throw new InputException("Журнал запуска 1С превысил 1 МиБ.");
        using var reader = new StreamReader(file, Encoding.UTF8);
        var text = reader.ReadToEnd();
        if (request.AccessCode is { Length: > 0 } code) text = text.Replace(code, "[скрыто]");
        return text.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static InputException Failure(OneCWorkerRequest request, string message)
    {
        var details = string.Join(" ", ReadLog(request).Where(line => line != Ready));
        return new InputException((message + " " + details[..Math.Min(1500, details.Length)]).Trim());
    }
}
