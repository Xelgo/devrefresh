using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DevRefresh;

internal sealed record IbcmdProcessResult(int ExitCode,string Output);

public sealed class IbcmdProcessRunner
{
    private static readonly UTF8Encoding StrictUtf8=new(false,true);

    internal async Task<IbcmdProcessResult> Run(ProcessStartInfo start,string? password,TimeSpan timeout,
        string[] secrets,CancellationToken token,string operationName="IBCMD",int maxOutputChars=8192,bool requireCompleteOutput=false,
        Encoding? outputFallback=null)
    {
        token.ThrowIfCancellationRequested();
        start.UseShellExecute=false;start.CreateNoWindow=true;start.WindowStyle=ProcessWindowStyle.Hidden;
        start.RedirectStandardInput=true;start.RedirectStandardOutput=true;start.RedirectStandardError=true;
        // Preserve each byte until we know whether this line is valid UTF-8. A BOM overrides this in StreamReader.
        start.StandardOutputEncoding=start.StandardErrorEncoding=outputFallback is null ? Encoding.UTF8 : Encoding.Latin1;
        start.StandardInputEncoding=new UTF8Encoding(false);
        using var process=new Process{StartInfo=start};
        try { if(!process.Start())throw new InputException($"Не удалось запустить {operationName}."); }
        catch(Win32Exception){throw new InputException($"Не удалось запустить {operationName}. Проверьте установку платформы и права службы.");}
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        async Task<(string Text,bool Truncated)> Drain(StreamReader reader)
        {
            var tail=new StringBuilder();
            var truncated=false;
            while(await reader.ReadLineAsync(deadline.Token) is {} line)
            {
                if(outputFallback is not null && reader.CurrentEncoding.CodePage==Encoding.Latin1.CodePage && !Ascii.IsValid(line))
                {
                    var bytes=Encoding.Latin1.GetBytes(line);
                    try { line=StrictUtf8.GetString(bytes); }
                    catch(DecoderFallbackException) { line=outputFallback.GetString(bytes); }
                }
                if(!requireCompleteOutput)
                    foreach(var secret in secrets.Where(x=>x.Length>0).OrderByDescending(x=>x.Length))
                        line=line.Replace(secret,"[скрыто]",StringComparison.Ordinal);
                line=new string(line.Where(x=>!char.IsControl(x) || x=='\t').ToArray());
                tail.AppendLine(!requireCompleteOutput && line.Length>2048?line[..2048]:line);
                if(tail.Length>maxOutputChars)
                {
                    truncated=true;
                    tail.Remove(0,tail.Length-maxOutputChars);
                }
            }
            return (tail.ToString(),truncated);
        }
        var stdout=Drain(process.StandardOutput);var stderr=Drain(process.StandardError);
        try
        {
            try
            {
                if(password is not null)await process.StandardInput.WriteLineAsync(password.AsMemory(),deadline.Token);
                process.StandardInput.Close();
            }
            catch(IOException) { } // Preserve diagnostics if IBCMD exited before reading stdin.
            await process.WaitForExitAsync(deadline.Token);
            var output=await Task.WhenAll(stdout,stderr);
            if(requireCompleteOutput && output.Any(x=>x.Truncated))throw new InputException($"Слишком большой ответ {operationName}.");
            var message=string.Join("\n",output.Select(x=>x.Text)).Trim();
            if(requireCompleteOutput && process.ExitCode!=0)
                foreach(var secret in secrets.Where(x=>x.Length>0).OrderByDescending(x=>x.Length))
                    message=message.Replace(secret,"[скрыто]",StringComparison.Ordinal);
            return new(process.ExitCode,message);
        }
        catch(OperationCanceledException)
        {
            if(!process.HasExited)process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync(CancellationToken.None);
            try{await Task.WhenAll(stdout,stderr);}catch(OperationCanceledException){}
            token.ThrowIfCancellationRequested();
            throw new InputException($"Превышен таймаут: {operationName}. Проверьте состояние целевой базы перед повтором.");
        }
        finally
        {
            if(!process.HasExited)
            {
                process.Kill(entireProcessTree:true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            deadline.Cancel();
            try{await Task.WhenAll(stdout,stderr);}catch(OperationCanceledException){}
        }
    }
}
