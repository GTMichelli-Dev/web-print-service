using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace WebPrintService.Services;

/// <summary>
/// Print client for Windows using PowerShell/WMI to enumerate printers
/// and native Windows print commands to send jobs.
/// </summary>
public class WindowsPrintClient : IPrintClient
{
    private readonly ILogger<WindowsPrintClient> _log;

    public WindowsPrintClient(ILogger<WindowsPrintClient> log)
    {
        _log = log;
    }

    public async Task<List<PrinterInfo>> GetPrintersAsync()
    {
        var printers = new List<PrinterInfo>();

        try
        {
            // The printer list and the default printer come back from ONE
            // powershell.exe. Two separate invocations each paid the shell's
            // start-up cost — the better part of a second on a scale house PC —
            // and enumerating printers is already the slowest thing this service
            // does, on every page load of every ticket grid.
            var (exitCode, output) = await RunPowerShellAsync(
                "$d=(Get-CimInstance -ClassName Win32_Printer -Filter \\\"Default=True\\\").Name; " +
                "Get-Printer | Select-Object Name, PrinterStatus, @{n='IsDefault';e={$_.Name -eq $d}} " +
                "| ConvertTo-Json -Compress");

            if (exitCode != 0)
            {
                _log.LogWarning("Get-Printer failed (exit {Code}): {Output}", exitCode, output);
                return printers;
            }

            if (string.IsNullOrWhiteSpace(output)) return printers;

            // PowerShell returns a single object (not array) if there's only one printer
            var json = output.Trim();
            if (!json.StartsWith("[")) json = $"[{json}]";

            _log.LogInformation("Printer JSON: {Json}", json);

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                var name = elem.TryGetProperty("Name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString() ?? "" : "";
                var statusNum = elem.TryGetProperty("PrinterStatus", out var ps) && ps.ValueKind == System.Text.Json.JsonValueKind.Number ? ps.GetInt32() : 0;
                var isDefault = elem.TryGetProperty("IsDefault", out var df) && df.ValueKind == System.Text.Json.JsonValueKind.True;

                // PrinterStatus: 0=Normal, 1=Paused, 2=Error, 3=PendingDeletion, 4=PaperJam, 5=PaperOut, 6=ManualFeed, 7=PaperProblem
                var status = statusNum switch
                {
                    0 => "idle",
                    1 => "paused",
                    2 => "error",
                    3 => "deleting",
                    4 => "paper jam",
                    5 => "paper out",
                    _ => "unknown"
                };

                printers.Add(new PrinterInfo
                {
                    PrinterId = name,
                    DisplayName = name,
                    Status = status,
                    IsDefault = isDefault,
                    Enabled = statusNum != 1 && statusNum != 3
                });
            }
        }
        catch (Exception ex)
        {
            _log.LogError("Failed to get Windows printers: {Msg}", ex.Message);
        }

        return printers;
    }

    public async Task<(bool success, string message)> PrintFileAsync(string printerId, string filePath, string? jobTitle = null, Func<string, Task>? onJobQueued = null)
    {
        try
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();

            // The Windows helpers below all block until the job is spooled, so the only
            // point we can announce "printing" is just before handing it to the spooler.
            if (onJobQueued != null)
            {
                try { await onJobQueued(""); }
                catch (Exception ex) { _log.LogWarning("onJobQueued callback failed: {Msg}", ex.Message); }
            }

            // For PDF files, use SumatraPDF if available, otherwise PowerShell Out-Printer
            if (ext == ".pdf")
            {
                return await PrintPdfAsync(printerId, filePath, jobTitle);
            }

            // For text files, use PowerShell Out-Printer
            if (ext is ".txt" or ".csv" or ".log")
            {
                var (ec, output) = await RunPowerShellAsync(
                    $"Get-Content \"{filePath}\" | Out-Printer -Name \"{printerId}\"", PrintTimeoutMs);
                return ec == 0
                    ? (true, $"Sent to {printerId}")
                    : (false, output);
            }

            // For images, use Windows print verb
            if (ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif")
            {
                return await PrintImageAsync(printerId, filePath);
            }

            // Default: try Start-Process with print verb
            var (exitCode, result) = await RunPowerShellAsync(
                $"Start-Process -FilePath \"{filePath}\" -Verb Print -ArgumentList '\"/d:{printerId}\"' -Wait -PassThru | Select-Object ExitCode",
                PrintTimeoutMs);
            return exitCode == 0
                ? (true, $"Sent to {printerId}")
                : (false, result);
        }
        catch (Exception ex)
        {
            _log.LogError("Print failed: {Msg}", ex.Message);
            return (false, ex.Message);
        }
    }

    public async Task<(bool success, string message)> PrintFromUrlAsync(string printerId, string url, string? jobTitle = null, HttpClient? http = null, Func<string, Task>? onJobQueued = null)
    {
        http ??= new HttpClient();
        var tempFile = Path.Combine(Path.GetTempPath(), $"print_{Guid.NewGuid():N}.pdf");

        try
        {
            // Timed separately from the spool below - see the same split in
            // CupsClient for why the two numbers are worth keeping apart.
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var response = await http.GetAsync(url);
            if (!response.IsSuccessStatusCode)
                return (false, $"Failed to download: HTTP {(int)response.StatusCode}");

            await using var fs = File.Create(tempFile);
            await response.Content.CopyToAsync(fs);
            fs.Close();

            var fetchedMs = sw.ElapsedMilliseconds;

            // Spool now ends when the spooler accepts the job, not when PrintFileAsync
            // returns - it waits for the job to drain. Splitting the two keeps "spool"
            // meaning what it did before and puts the printer's own time in "print",
            // which is the number an operator feels as the wait for the ticket.
            long spooledMs = -1;
            var result = await PrintFileAsync(printerId, tempFile, jobTitle, async jobId =>
            {
                spooledMs = sw.ElapsedMilliseconds;
                if (onJobQueued != null) await onJobQueued(jobId);
            });

            var spoolEnd = spooledMs < 0 ? sw.ElapsedMilliseconds : spooledMs;
            _log.LogInformation("Print timing for {Printer}: fetch {FetchMs}ms, spool {SpoolMs}ms, print {PrintMs}ms",
                printerId, fetchedMs, spoolEnd - fetchedMs, sw.ElapsedMilliseconds - spoolEnd);
            return result;
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    public async Task<string> GetPrinterStatusAsync(string printerId)
    {
        var (exitCode, output) = await RunPowerShellAsync(
            $"Get-Printer -Name \"{printerId}\" | Select-Object Name, PrinterStatus, JobCount | ConvertTo-Json -Compress");
        return exitCode == 0 ? output.Trim() : $"Error: {output.Trim()}";
    }

    public async Task<bool> IsAvailableAsync()
    {
        try
        {
            var (exitCode, _) = await RunPowerShellAsync("Get-Printer | Select-Object -First 1 Name");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(bool success, string message)> PrintPdfAsync(string printerId, string filePath, string? jobTitle)
    {
        // Try SumatraPDF (common free PDF printer tool)
        var sumatraPath = FindSumatraPdf();
        if (sumatraPath != null)
        {
            // -print-settings "disable-auto-rotation": by default SumatraPDF rotates
            // the page 90 degrees to match the printer's default paper orientation.
            // That turns portrait tickets and labels landscape on any PC whose
            // printer default is landscape - while a PC WITHOUT SumatraPDF (using
            // the shell fallback) prints the same file portrait, so two scale houses
            // disagree on identical input. Printing in the authored orientation makes
            // every PC consistent. Changing the printer's orientation by hand does not
            // fix it: this is content rotation, not paper orientation.
            var args = $"-print-to \"{printerId}\" -print-settings \"disable-auto-rotation\" -silent \"{filePath}\"";
            var (ec, output) = await RunCommandAsync(sumatraPath, args);
            return ec == 0
                ? (true, $"Sent to {printerId} via SumatraPDF")
                : (false, $"SumatraPDF error: {output}");
        }

        // Try PDFtoPrinter (free command-line tool)
        var pdfToPrinterPath = FindPdfToPrinter();
        if (pdfToPrinterPath != null)
        {
            var (ec2, output2) = await RunCommandAsync(pdfToPrinterPath, $"\"{filePath}\" \"{printerId}\"");
            return ec2 == 0
                ? (true, $"Sent to {printerId} via PDFtoPrinter")
                : (false, $"PDFtoPrinter error: {output2}");
        }

        // No winget fallback here on purpose. winget is absent on Server LTSC
        // and on plenty of scale-house PCs, and under the LocalSystem service
        // account it either is not on PATH ("cannot find the file specified")
        // or installs per-user into a profile this service cannot read - so the
        // attempt only ever delayed the real error. deploy/install.ps1 stages
        // the portable exe into <install dir>\tools instead, so reaching this
        // point means that step was skipped or its download was blocked.
        _log.LogWarning(@"No silent PDF printer found. Re-run deploy\install.ps1 to provision SumatraPDF (tools\SumatraPDF.exe), or drop PDFtoPrinter.exe in the install folder.");

        // Last resort fallback: Start-Process with PrintTo verb (may open a dialog)
        _log.LogWarning("Using fallback print method - it wants a desktop, so it does nothing under a service account.");
        var (exitCode, result) = await RunPowerShellAsync(
            $"Start-Process -FilePath \"{filePath}\" -Verb PrintTo -ArgumentList '\"{printerId}\"' -Wait -WindowStyle Hidden",
            PrintTimeoutMs);
        return exitCode == 0
            ? (true, $"Sent to {printerId}")
            : (false, result);
    }

    private async Task<(bool success, string message)> PrintImageAsync(string printerId, string filePath)
    {
        // Use rundll32 to print images
        var args = $"shimgvw.dll,ImageView_PrintTo /pt \"{filePath}\" \"{printerId}\"";
        var (exitCode, output) = await RunCommandAsync("rundll32.exe", args);
        return exitCode == 0
            ? (true, $"Sent to {printerId}")
            : (false, output);
    }

    private static string? FindPdfToPrinter()
    {
        var paths = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "PDFtoPrinter.exe"),
            @"C:\Program Files\PDFtoPrinter\PDFtoPrinter.exe",
            @"C:\Program Files (x86)\PDFtoPrinter\PDFtoPrinter.exe",
        };
        return paths.FirstOrDefault(File.Exists);
    }

    private string? FindSumatraPdf()
    {
        var paths = new[]
        {
            // Staged by deploy/install.ps1 - checked first, and the location
            // the LocalSystem service account is certain to be able to read.
            Path.Combine(AppContext.BaseDirectory, "tools", "SumatraPDF.exe"),
            Path.Combine(AppContext.BaseDirectory, "SumatraPDF.exe"),
            @"C:\Program Files\SumatraPDF\SumatraPDF.exe",
            @"C:\Program Files (x86)\SumatraPDF\SumatraPDF.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"SumatraPDF\SumatraPDF.exe"),
            // winget installs to various locations
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages\SumatraPDF.SumatraPDF_Microsoft.Winget.Source_8wekyb3d8bbwe\SumatraPDF.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"SumatraPDF\SumatraPDF.exe"),
        };

        var found = paths.FirstOrDefault(File.Exists);
        if (found != null) return found;

        // Try to find it via where command
        try
        {
            var psi = new ProcessStartInfo("where", "SumatraPDF.exe")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                var output = proc.StandardOutput.ReadLine();
                proc.WaitForExit(3000);
                if (!string.IsNullOrWhiteSpace(output) && File.Exists(output))
                {
                    _log.LogInformation("Found SumatraPDF at: {Path}", output);
                    return output;
                }
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Printer queries (Get-Printer and the like) get 30s. They normally take a
    /// second or two, but an offline network printer or a stuck spooler can make
    /// Get-Printer hang for good, and every page load and health check would then
    /// wait on it forever. Printing passes a longer limit.
    /// </summary>
    private const int QueryTimeoutMs = 30_000;

    /// <summary>Printing waits for the job to leave the spooler, so it gets longer.</summary>
    private const int PrintTimeoutMs = 300_000;

    private static async Task<(int exitCode, string output)> RunPowerShellAsync(string script, int timeoutMs = QueryTimeoutMs)
    {
        return await RunCommandAsync("powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"",
            timeoutMs);
    }

    private static async Task<(int exitCode, string output)> RunCommandAsync(string command, string args, int timeoutMs = PrintTimeoutMs)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = command,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();

        // Read both streams at once: reading one to the end first can deadlock
        // when the process fills the other's pipe buffer.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return (-1, $"{Path.GetFileName(command)} did not finish within {timeoutMs / 1000}s and was stopped.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var output = string.IsNullOrEmpty(stderr) ? stdout : $"{stdout}\n{stderr}";
        return (process.ExitCode, output);
    }
}
