using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;

public sealed class BsFrameSqlCodec(string runtimeDirectory)
{
    public async Task<string> ConvertAsync(string mode, string value, CancellationToken cancellationToken)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the PageManager executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(BsFrameSqlCodec).Assembly.Location);
        start.ArgumentList.Add("--bsframe-sql-codec");
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(runtimeDirectory);

        using var worker = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the BSFrame codec.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var output = worker.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = worker.StandardError.ReadToEndAsync(deadline.Token);
            await worker.StandardInput.WriteAsync(value.AsMemory(), deadline.Token);
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(deadline.Token);
            await errors;
            var result = await output;
            if (worker.ExitCode != 0 || string.IsNullOrWhiteSpace(result))
                throw new InvalidOperationException($"BSFrame codec failed with exit code {worker.ExitCode}.");
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("BSFrame codec timed out.");
        }
        finally
        {
            if (!worker.HasExited) worker.Kill(entireProcessTree: true);
        }
    }

    internal static async Task<int> RunWorker(string mode, string runtimeDirectory)
    {
        if (mode is not ("encrypt" or "decrypt")) return 2;
        try
        {
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeDirectory)) + Path.DirectorySeparatorChar;
            // Keep the framework's path and license configuration inside the child process.
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", directory);
            AssemblyLoadContext.Default.Resolving += (_, name) => Resolve(directory, name);
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, "BSFrameNet6Base.dll"));
            var helper = assembly.GetType("BSFrameNet6Base.DeOrEncryptHelper", throwOnError: true)!;
            var method = helper.GetMethod(mode == "encrypt" ? "GetEncryptData" : "GetDecryptData")!;
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            var input = await Console.In.ReadToEndAsync();
            object?[] arguments = ["A", input, 0, ""];
            var output = method.Invoke(null, arguments) as string;
            if (arguments[2] is not 0 || string.IsNullOrWhiteSpace(output) || output == input) return 3;
            await Console.Out.WriteAsync(output);
            return 0;
        }
        catch (Exception)
        {
            // The parent reports configuration or licensing failure without exposing SQL or license data.
            return 4;
        }
    }

    private static Assembly? Resolve(string directory, AssemblyName name)
    {
        var file = Path.Combine(directory, name.Name + ".dll");
        return File.Exists(file) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(file) : null;
    }
}
