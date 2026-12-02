using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SC.ScriptForge.Core;

namespace SC.ScriptForge.Windows;

public sealed class WindowsPrivilegeService : IPrivilegeService
{
    public bool IsProcessElevated()
    {
        if (!Native.OpenProcessToken(Native.GetCurrentProcess(), 0x0008, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            if (!Native.GetTokenInformation(token, 20, out var elevation, sizeof(int), out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return elevation != 0;
        }
    }
    public Task<PermissionCheckResult> CheckAsync(OperationDescriptor operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Descriptors supplied by callers cannot grant arbitrary operations.
        var result = operation.Id switch
        {
            "inventory.read" => new(true, PermissionRequirement.CurrentUser, L("Чтение доступных данных; каждый источник проверяет доступ отдельно.", "Reads available data; each source checks access separately.")),
            "script.run" => new(true, PermissionRequirement.CurrentUser, L("Выполнение с текущим токеном. Доступ к ресурсам определяет Windows.", "Runs with the current token. Windows decides access to resources.")),
            "external.connect" => new(false, PermissionRequirement.ExternalAuthorization, L("Права проверяет целевой сервер.", "The target server checks permissions."), L("Авторизуйтесь на целевом ресурсе; локальное повышение не предоставляет доменные права.", "Sign in to the target resource; local elevation does not grant domain rights.")),
            _ => new PermissionCheckResult(false, operation.Requirement, L("Операция не зарегистрирована.", "The operation is not registered."))
        };
        return Task.FromResult(result);
    }
    private static class Native
    {
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int info, int length, out int returnLength);
    }
}
