namespace Vault.Core.Tests;

/// <summary>Finds files of the repository from a test, wherever the test assembly was built.</summary>
public static class RepoPaths
{
    /// <summary>The repository root: the folder that holds Package.swift, Resources/ and Tests/.</summary>
    public static string Root { get; } = FindRoot();

    public static string Resources => Path.Combine(Root, "Resources");
    /// <summary>The shared (macOS and Windows) fixtures and JavaScript tests.</summary>
    public static string SharedTests => Path.Combine(Root, "Tests");
    /// <summary>Fixtures of the Swift core tests, e.g. cargo-handoff-vectors.json.</summary>
    public static string CoreFixtures => Path.Combine(Root, "Tests", "VaultCoreTests", "Fixtures");

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Package.swift")) && Directory.Exists(Path.Combine(directory.FullName, "windows")))
                return directory.FullName;
        }
        throw new InvalidOperationException("Could not find the repository root above " + AppContext.BaseDirectory);
    }
}

/// <summary>A private temporary folder that is removed when the test ends.</summary>
public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vault-test-" + Guid.NewGuid().ToString("N"));

    public TempDirectory() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
