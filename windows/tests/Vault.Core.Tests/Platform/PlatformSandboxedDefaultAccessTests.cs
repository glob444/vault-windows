using Vault.Core;
using static Vault.Core.Tests.PlatformTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// A sandboxed child must start whatever default access list Vault's own token has. With User Account
/// Control off, Explorer gives programs a list that names only Administrators, SYSTEM and the logon session
/// (read and execute). A low-integrity child that inherited it ended at once with STATUS_DLL_INIT_FAILED.
/// Git Bash hid that: MSYS puts the user into the list of every process it starts. So the test gives the
/// test runner's token such a list for a moment, whichever shell started it.
/// </summary>
[Collection(PlatformSerialCollection.Name)]
public sealed class PlatformSandboxedDefaultAccessTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ChildStartsWhenVaultsDefaultAccessListNamesNothingTheChildHolds(bool lowIntegrity, bool restricted)
    {
        int code;
        using (OwnDefaultAccessList("D:(A;;GA;;;BA)(A;;GA;;;SY)"))
        {
            using var process = SandboxedProcess.Start(new SandboxedProcessOptions
            {
                Executable = Cmd,
                Arguments = ["/d", "/c", "echo ok"],
                WorkingDirectory = Environment.SystemDirectory,
                Environment = SystemEnvironment(),
                LowIntegrity = lowIntegrity,
                RestrictedToken = restricted,
                DiscardStandardError = true,
            });
            var output = ReadTextToEndAsync(process.StandardOutput);
            code = await ExitCodeAsync(process);
            Assert.Equal("ok", (await output).Trim());
        }
        Assert.Equal(0, code);
    }

    /// <summary>Replaces the default access list of the test runner's token until disposed.</summary>
    private static unsafe Restore OwnDefaultAccessList(string sddl)
    {
        Assert.True(PlatformNative.OpenProcessToken(PlatformNative.GetCurrentProcess(), PlatformNative.TokenQuery | PlatformNative.TokenAdjustDefault, out var token));
        // TOKEN_DEFAULT_DACL: one pointer to the list, which follows it in the same buffer.
        _ = PlatformNative.GetTokenInformation(token, PlatformNative.TokenDefaultDacl, null, 0, out var length);
        // Unmanaged: the pointer inside must stay valid until the list is put back.
        var saved = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc(length);
        var restore = new Restore(token, saved);
        Assert.True(PlatformNative.GetTokenInformation(token, PlatformNative.TokenDefaultDacl, saved, length, out _));
        Assert.True(PlatformNative.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, 0));
        using (descriptor)
        {
            Assert.True(PlatformNative.GetSecurityDescriptorDacl(descriptor.DangerousGetHandle(), out var present, out var list, out _));
            Assert.NotEqual(0, present);
            Assert.True(PlatformNative.SetTokenInformation(token, PlatformNative.TokenDefaultDacl, &list, (uint)sizeof(nint)));
        }
        return restore;
    }

    private sealed unsafe class Restore(SafeKernelHandle token, byte* saved) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                Assert.True(PlatformNative.SetTokenInformation(token, PlatformNative.TokenDefaultDacl, saved, (uint)sizeof(nint)));
            }
            finally
            {
                System.Runtime.InteropServices.NativeMemory.Free(saved);
                token.Dispose();
            }
        }
    }
}
