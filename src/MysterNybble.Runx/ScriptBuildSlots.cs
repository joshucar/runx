using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MysterNybble.Runx;

// A running file-based app can keep its build outputs locked on Windows. Reuse the lowest
// free slot so sequential runs still benefit from the SDK's incremental build.
internal static class ScriptBuildSlots
{
    // Discovery and dry runs describe the command without creating files or claiming a slot.
    public const string Placeholder = "<build-slot>";

    public static async Task<ProcessResult> RunAsync(
        ProcessRequest request,
        string? runxHome,
        IProcessRunner processRunner,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        if (runxHome is null)
        {
            error.WriteLine($"Set {PersonalTasksSettings.HomeVariable} to a writable directory to build task '{request.TaskName}'.");
            return new ProcessResult(1);
        }

        SafeFileHandle handle;
        string slot;
        try
        {
            handle = Claim(runxHome, request.ConfigPath, out slot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"Failed to reserve a build folder for task '{request.TaskName}': {ex.Message}");
            return new ProcessResult(1);
        }

        using (handle)
        {
            string[] arguments = request.Arguments.ToArray();
            arguments[Array.IndexOf(arguments, Placeholder)] = slot;
            return await processRunner.RunAsync(request with { Arguments = arguments }, error, cancellationToken);
        }
    }

    private static SafeFileHandle Claim(string runxHome, string scriptPath, out string slot)
    {
        string path = Path.GetFullPath(scriptPath);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path));
        string directory = Path.Combine(runxHome, "builds", Convert.ToHexStringLower(hash.AsSpan(0, 16)));
        Directory.CreateDirectory(directory);

        for (int index = 0; ; index++)
        {
            slot = Path.Combine(directory, index.ToString(CultureInfo.InvariantCulture));
            try
            {
                // The open handle owns the slot. A leftover lock file can always be reopened.
                return File.OpenHandle(slot + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                // Another run owns this slot. Other I/O errors must fail the task.
            }
        }
    }

    // Windows reports ERROR_SHARING_VIOLATION. Unix exposes the native EWOULDBLOCK errno.
    private static bool IsSharingViolation(IOException ex) => OperatingSystem.IsWindows()
        ? ex.HResult == unchecked((int)0x80070020)
        : ex.HResult == (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11);
}
