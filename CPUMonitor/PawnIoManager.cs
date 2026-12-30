using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using LibreHardwareMonitor.PawnIo;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace CPUMonitor;

public enum PawnIoInstallOutcome
{
    Installed,
    RebootRequired,
    Cancelled,
    Failed
}

public readonly record struct PawnIoInstallResult(PawnIoInstallOutcome Outcome, string Message)
{
    public bool Succeeded => Outcome is PawnIoInstallOutcome.Installed or PawnIoInstallOutcome.RebootRequired;
}

internal static class PawnIoManager
{
    private const string UninstallSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO";
    private const string ServiceSubKey = @"SYSTEM\CurrentControlSet\Services\PawnIO";
    private const string OfficialDownloadUrl =
        "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";
    private const int ErrorSuccessRebootRequired = 3010;
    private const int ErrorCancelled = 1223;
    private const string SetupFileName = "PawnIO_setup.exe";

    /// <summary>
    /// True when LibreHardwareMonitor's current process already detected PawnIO at startup.
    /// Note: LHM caches this value in a static constructor, so a restart is needed after installing.
    /// </summary>
    public static bool IsLoadedInCurrentProcess
    {
        get
        {
            try
            {
                return PawnIo.IsInstalled;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Live check against the Windows registry and service registration (not cached by LHM).
    /// </summary>
    public static bool IsDriverInstalled => IsLoadedInCurrentProcess || GetRegistryVersion() != null || HasServiceKey();

    public static bool NeedsRestartToActivate => IsDriverInstalled && !IsLoadedInCurrentProcess;

    public static string? GetInstalledVersion()
    {
        var regVersion = GetRegistryVersion();
        if (!string.IsNullOrWhiteSpace(regVersion))
            return regVersion;

        try
        {
            return PawnIo.Version?.ToString();
        }
        catch
        {
            return null;
        }
    }

    public static string GetStatusSummary()
    {
        if (IsLoadedInCurrentProcess)
        {
            var version = GetInstalledVersion();
            return string.IsNullOrWhiteSpace(version)
                ? "PawnIO activo — lectura directa del CPU habilitada."
                : $"PawnIO v{version} activo — lectura directa del CPU habilitada.";
        }

        if (IsDriverInstalled)
        {
            var version = GetInstalledVersion();
            return string.IsNullOrWhiteSpace(version)
                ? "PawnIO instalado — reinicia el widget para activar los sensores del CPU."
                : $"PawnIO v{version} instalado — reinicia el widget para activar los sensores del CPU.";
        }

        return "PawnIO no instalado — necesario para leer la temperatura real del CPU en Windows 10 y 11.";
    }

    private static string? GetRegistryVersion()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(UninstallSubKey, false);
                var version = key?.GetValue("DisplayVersion") as string;
                if (!string.IsNullOrWhiteSpace(version))
                    return version.Trim();
            }
            catch
            {
            }
        }

        return null;
    }

    private static bool HasServiceKey()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(ServiceSubKey, false);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<PawnIoInstallResult> DownloadAndInstallAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? tempFile = null;
        bool deleteInstaller = false;

        try
        {
            string installerPath = FindLocalInstaller();
            if (string.IsNullOrEmpty(installerPath))
            {
                progress?.Report("Descargando instalador oficial de PawnIO...");

                string tempDir = Path.Combine(Path.GetTempPath(), "CPUMonitor");
                Directory.CreateDirectory(tempDir);
                tempFile = Path.Combine(tempDir, SetupFileName);
                deleteInstaller = true;

                using var client = new HttpClient
                {
                    Timeout = TimeSpan.FromSeconds(45)
                };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("CPUMonitor/1.0");

                using var response = await client.GetAsync(
                    OfficialDownloadUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var localStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await remoteStream.CopyToAsync(localStream, cancellationToken);
                }

                installerPath = tempFile;
            }
            else
            {
                progress?.Report("Usando instalador local de PawnIO...");
            }

            if (!IsValidPeFile(installerPath))
            {
                return new PawnIoInstallResult(
                    PawnIoInstallOutcome.Failed,
                    "El archivo descargado no es un ejecutable de Windows válido.");
            }

            progress?.Report("Verificando firma digital del instalador...");
            if (!VerifyAuthenticodeSignature(installerPath))
            {
                return new PawnIoInstallResult(
                    PawnIoInstallOutcome.Failed,
                    "No se pudo verificar la firma digital del instalador de PawnIO. Instalación cancelada por seguridad.");
            }

            progress?.Report("Instalando controlador PawnIO...");

            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "-install -silent",
                UseShellExecute = !Environment.IsPrivilegedProcess,
                CreateNoWindow = Environment.IsPrivilegedProcess,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            if (!Environment.IsPrivilegedProcess)
                psi.Verb = "runas";

            using var process = Process.Start(psi);
            if (process == null)
            {
                return new PawnIoInstallResult(
                    PawnIoInstallOutcome.Failed,
                    "No se pudo iniciar el instalador de PawnIO.");
            }

            await process.WaitForExitAsync(cancellationToken);

            return process.ExitCode switch
            {
                0 => new PawnIoInstallResult(
                    PawnIoInstallOutcome.Installed,
                    "PawnIO se instaló correctamente."),
                ErrorSuccessRebootRequired => new PawnIoInstallResult(
                    PawnIoInstallOutcome.RebootRequired,
                    "PawnIO se instaló correctamente, pero requiere reiniciar Windows para activarse."),
                ErrorCancelled => new PawnIoInstallResult(
                    PawnIoInstallOutcome.Cancelled,
                    "Instalación cancelada por el usuario."),
                _ => new PawnIoInstallResult(
                    PawnIoInstallOutcome.Failed,
                    $"El instalador de PawnIO terminó con código de error {process.ExitCode}.")
            };
        }
        catch (OperationCanceledException)
        {
            return new PawnIoInstallResult(
                PawnIoInstallOutcome.Cancelled,
                "Descarga o instalación cancelada.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new PawnIoInstallResult(
                PawnIoInstallOutcome.Cancelled,
                "Se canceló la solicitud de permisos de administrador.");
        }
        catch (HttpRequestException ex)
        {
            return new PawnIoInstallResult(
                PawnIoInstallOutcome.Failed,
                $"No se pudo descargar PawnIO ({ex.Message}). Verifica tu conexión o coloca PawnIO_setup.exe junto a CPUMonitor.exe.");
        }
        catch (Exception ex)
        {
            return new PawnIoInstallResult(
                PawnIoInstallOutcome.Failed,
                $"Error al instalar PawnIO: {ex.Message}");
        }
        finally
        {
            if (deleteInstaller && !string.IsNullOrEmpty(tempFile))
            {
                try
                {
                    if (File.Exists(tempFile))
                        File.Delete(tempFile);
                }
                catch
                {
                }
            }
        }
    }

    public static void RestartApplication()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
                return;

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
            };

            Process.Start(psi);
            if (Application.Current?.MainWindow is MainWindow mainWindow)
                mainWindow.PrepareForExit();
            Application.Current?.Shutdown();
        }
        catch
        {
        }
    }

    private static string FindLocalInstaller()
    {
        try
        {
            string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrEmpty(exeDir))
            {
                string candidate = Path.Combine(exeDir, SetupFileName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        catch
        {
        }

        return string.Empty;
    }

    private static bool IsValidPeFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 4096)
                return false;

            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
    }

    // =========================================
    // VALIDACIÓN DE FIRMA AUTHENTICODE (WINTRUST)
    // =========================================
    private static readonly Guid WintrustActionGenericVerifyV2 =
        new("{00AAC56B-CD44-11d0-8CC2-00C04FC295EE}");

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_WHOLECHAIN = 1;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint StructSize;
        public IntPtr FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint StructSize;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UIChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr FileInfoPtr;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProvFlags;
        public uint UIContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionId, ref WinTrustData pWvtData);

    private static bool VerifyAuthenticodeSignature(string filePath)
    {
        IntPtr pathPtr = Marshal.StringToCoTaskMemUni(filePath);
        IntPtr fileInfoPtr = IntPtr.Zero;
        var trustData = new WinTrustData();

        try
        {
            var fileInfo = new WinTrustFileInfo
            {
                StructSize = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                FilePath = pathPtr,
                FileHandle = IntPtr.Zero,
                KnownSubject = IntPtr.Zero
            };

            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            trustData = new WinTrustData
            {
                StructSize = (uint)Marshal.SizeOf<WinTrustData>(),
                UIChoice = WTD_UI_NONE,
                RevocationChecks = WTD_REVOKE_WHOLECHAIN,
                UnionChoice = WTD_CHOICE_FILE,
                FileInfoPtr = fileInfoPtr,
                StateAction = WTD_STATEACTION_VERIFY
            };

            int result = WinVerifyTrust(new IntPtr(-1), WintrustActionGenericVerifyV2, ref trustData);
            return result == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (trustData.StateData != IntPtr.Zero)
            {
                trustData.StateAction = WTD_STATEACTION_CLOSE;
                _ = WinVerifyTrust(new IntPtr(-1), WintrustActionGenericVerifyV2, ref trustData);
            }

            if (fileInfoPtr != IntPtr.Zero)
            {
                Marshal.DestroyStructure<WinTrustFileInfo>(fileInfoPtr);
                Marshal.FreeCoTaskMem(fileInfoPtr);
            }

            if (pathPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(pathPtr);
        }
    }
}
