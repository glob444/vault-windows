using System.Text.Json;
using Vault.Core;

namespace Vault.Core.Tests;

public sealed class PlatformCommandLineTests
{
    private const string Program = @"C:\Program Files\Vault Test\node.exe";

    /// <summary>Arguments chosen to break naive quoting.</summary>
    public static readonly string[][] HostileArgumentLists =
    [
        [],
        [""],
        ["", "", ""],
        ["plain"],
        ["two words"],
        ["tab\there"],
        ["\""],
        ["\"\""],
        ["say \"hi\""],
        ["\\"],
        ["\\\\"],
        ["trailing\\"],
        ["trailing space \\"],
        ["trailing two \\\\"],
        ["C:\\Program Files\\Vault\\"],
        ["\\\"", "\\\\\"", "\\\\\\\""],
        ["a\\\"b c\\\\"],
        ["\"quoted whole\""],
        ["--user-data-dir=C:\\Users\\Test User\\AppData\\Local\\Vault\\Profiles\\0a1b\\"],
        ["--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", "--proxy-bypass-list=<-loopback>;http://127.0.0.1:1"],
        ["%PATH%", "^caret", "a&b", "a|b", "<in>", "!bang!", "(paren)", "semi;colon", "comma,", "equals=", "'single'", "`tick`", "$dollar"],
        ["ünïcödé", "日本語 のテキスト", "смешанный \"текст\"", "😀 emoji \\", "\u00A0nbsp\u00A0", "\u2028line\u2028separator", "combining e\u0301"],
        ["line\nbreak", "carriage\rreturn", "vertical\vtab", "form\ffeed"],
        [" leading", "trailing ", "  ", "\t"],
        ["http://127.0.0.1:1234/browser/capture#{\"a\":\"b c\",\"d\":[1,2]}"],
        [new string('\\', 300), new string('"', 300), new string(' ', 300)],
    ];

    public static TheoryData<int> HostileIndexes()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < HostileArgumentLists.Length; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(HostileIndexes))]
    public void BuiltCommandLineSplitsBackToTheSameArguments(int index)
    {
        var arguments = HostileArgumentLists[index];
        var line = WindowsCommandLine.Build(Program, arguments);
        Assert.Equal([Program, .. arguments], WindowsCommandLine.Split(line));
    }

    [Fact]
    public void RandomArgumentListsRoundTripThroughTheSystemParser()
    {
        // A fixed seed: the same ten thousand cases on every run.
        var random = new Random(20261217);
        string[] alphabet = [" ", "\t", "\"", "\\", "\\", "\"", "a", "B", "é", "漢", "😀", "%", "^", "&", "=", "-", "/", "\n", "'"];
        for (var round = 0; round < 10_000; round++)
        {
            var arguments = new string[random.Next(0, 6)];
            for (var i = 0; i < arguments.Length; i++)
            {
                var length = random.Next(0, 12);
                arguments[i] = string.Concat(Enumerable.Range(0, length).Select(_ => alphabet[random.Next(alphabet.Length)]));
            }
            var line = WindowsCommandLine.Build(Program, arguments);
            var split = WindowsCommandLine.Split(line);
            if (!split.SequenceEqual([Program, .. arguments]))
                Assert.Fail("Round " + round + ": " + JsonSerializer.Serialize(arguments) + " became " + line + " and came back as " + JsonSerializer.Serialize(split));
        }
    }

    [Fact]
    public void QuotingFollowsTheDocumentedRules()
    {
        Assert.Equal("plain", WindowsCommandLine.Quote("plain"));
        Assert.Equal("C:\\dir\\file", WindowsCommandLine.Quote("C:\\dir\\file")); // backslashes alone need nothing
        Assert.Equal("\"\"", WindowsCommandLine.Quote(""));
        Assert.Equal("\"two words\"", WindowsCommandLine.Quote("two words"));
        Assert.Equal("\"C:\\Program Files\\\\\"", WindowsCommandLine.Quote("C:\\Program Files\\")); // doubled before the closing quote
        Assert.Equal("\"say \\\"hi\\\"\"", WindowsCommandLine.Quote("say \"hi\""));
        Assert.Equal("\"a\\\\\\\"b\"", WindowsCommandLine.Quote("a\\\"b")); // one backslash and a quote: three backslashes, quote
        Assert.Equal("\"" + Program + "\" a \"b c\" \"\"", WindowsCommandLine.Build(Program, ["a", "b c", ""]));
        Assert.Equal("\"" + Program + "\"", WindowsCommandLine.Build(Program, []));
    }

    [Fact]
    public void WhatCannotBePassedIsRejected()
    {
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Build("C:\\bad\"name.exe", []));
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Build("C:\\bad\0name.exe", []));
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Build("", []));
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Build(Program, ["nul\0inside"]));
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Quote("nul\0inside"));
        Assert.Throws<ArgumentNullException>(() => WindowsCommandLine.Build(Program, [null!]));
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Build(Program, [new string('x', WindowsCommandLine.MaximumLength)]));
        // The longest line that fits is accepted and survives the round trip.
        var longest = new string('x', WindowsCommandLine.MaximumLength - Program.Length - 3);
        Assert.Equal([Program, longest], WindowsCommandLine.Split(WindowsCommandLine.Build(Program, [longest])));
    }

    [Fact]
    public void SplitHandlesCommandLinesWrittenByOthers()
    {
        Assert.Empty(WindowsCommandLine.Split(""));
        Assert.Empty(WindowsCommandLine.Split("  \t "));
        Assert.Equal(["chrome.exe", "--type=renderer", "--user-data-dir=C:\\A B\\c"],
            WindowsCommandLine.Split("chrome.exe --type=renderer \"--user-data-dir=C:\\A B\\c\""));
        Assert.Equal(["C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe", "--flag"],
            WindowsCommandLine.Split("\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\"   --flag  "));
        Assert.Equal(["a.exe", "x y", "z"], WindowsCommandLine.Split("a.exe x\" \"y z"));
    }

    [Fact]
    public async Task ARealProgramReceivesExactlyTheArgumentsGiven()
    {
        // CommandLineToArgvW is one parser; the C runtime inside Node is another. Both must agree.
        using var folder = new TempDirectory();
        var all = HostileArgumentLists.SelectMany(list => list).Where(argument => argument.Length < 100).ToArray();
        using var process = PlatformTestSupport.StartNode(folder, "process.stdout.write(JSON.stringify(process.argv.slice(2)));", all);
        var output = PlatformTestSupport.ReadTextToEndAsync(process.StandardOutput);
        var errors = PlatformTestSupport.ReadTextToEndAsync(process.StandardError!);
        Assert.True(await PlatformTestSupport.ExitCodeAsync(process) == 0, await errors);
        Assert.Equal(all, JsonSerializer.Deserialize<string[]>(await output));
    }

    [Fact]
    public void EnvironmentBlockIsSortedTerminatedAndStrict()
    {
        static string Text(Dictionary<string, string> variables) => new(ChildEnvironment.Block(variables));

        Assert.Equal("\0\0", Text([]));
        Assert.Equal("A=1\0\0", Text(new() { ["A"] = "1" }));
        Assert.Equal("alpha=\0Beta=x=y\0ZETA=last one\0\0", Text(new() { ["ZETA"] = "last one", ["alpha"] = "", ["Beta"] = "x=y" }));
        Assert.Equal("SystemRoot=C:\\WINDOWS\0ünï=日本\0\0", Text(new() { ["ünï"] = "日本", ["SystemRoot"] = "C:\\WINDOWS" }));

        Assert.Throws<ArgumentException>(() => Text(new() { [""] = "x" }));
        Assert.Throws<ArgumentException>(() => Text(new() { ["A=B"] = "x" }));
        Assert.Throws<ArgumentException>(() => Text(new() { ["A\0"] = "x" }));
        Assert.Throws<ArgumentException>(() => Text(new() { ["A"] = "x\0y" }));
        Assert.Throws<ArgumentException>(() => Text(new() { ["Path"] = "1", ["PATH"] = "2" }));
    }

    [Fact]
    public void EnvironmentFromCurrentCopiesOnlyTheNamedVariables()
    {
        var system = ChildEnvironment.FromCurrent(ChildEnvironment.SystemNames);
        Assert.Equal(Environment.GetEnvironmentVariable("SystemRoot"), system["SystemRoot"]);
        Assert.Equal(Environment.GetEnvironmentVariable("SystemRoot"), system["SYSTEMROOT"]); // names ignore case
        Assert.All(system.Keys, name => Assert.Contains(name, ChildEnvironment.SystemNames, StringComparer.OrdinalIgnoreCase));

        var extended = ChildEnvironment.FromCurrent(["SystemRoot", "VAULT_TEST_SURELY_NOT_SET"], new Dictionary<string, string> { ["TZ"] = "UTC", ["systemroot"] = "X:\\" });
        Assert.Equal(2, extended.Count);
        Assert.Equal("X:\\", extended["SystemRoot"]); // extra wins, whatever its case
        Assert.Equal("UTC", extended["TZ"]);
        Assert.All(ChildEnvironment.SystemNames, name => Assert.Contains(name, ChildEnvironment.DesktopNames));
    }
}
