using System.Security;

using Microsoft.Win32;

using NUnit.Framework;

namespace Rhino.AI.Server.Tests;

// RH-100462: the value rules behind DisableRhinoMCP / DisableRhinoAITools must match CRhinoApp's
// RhIsDisabledByMachinePolicy in rhino3.cpp: a missing key or value, 0/n/f, or a zero DWORD/QWORD means
// allowed; any other value turns it off, a REG_EXPAND_SZ is judged as stored, never expanded, and a key or
// value that can't be read turns it off (fail closed).
[TestFixture]
#pragma warning disable CA1416 // the registry tests run on Windows only (Assume in WithScratchKey)
public class MachinePolicyTests
{
    // A scratch key under HKCU (never HKLM), for the tests that need real registry value types.
    private const string ScratchKeyPath = @"Software\McNeel\RH-100462-MachinePolicyTests";

    // Runs test with the scratch key's path, then deletes the key.
    private static void WithScratchKey(Action<RegistryKey> fill, Action<string> test)
    {
        Assume.That(OperatingSystem.IsWindows(), "Registry value types are Windows only.");
        string path = $"{ScratchKeyPath}-{Guid.NewGuid():N}";
        try
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(path))
                fill(key);
            test(path);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    private static bool Read(string path, string valueName) =>
        MachinePolicy.IsDisabled(() => Registry.CurrentUser.OpenSubKey(path), valueName);

    [Test]
    public void MissingKey_IsNotDisabled() =>
        Assert.That(MachinePolicy.IsDisabled(() => null, "DisableRhinoMCP"), Is.False);

    [Test]
    public void MissingKeyOnDisk_IsNotDisabled()
    {
        Assume.That(OperatingSystem.IsWindows(), "Registry is Windows only.");
        Assert.That(Read($"{ScratchKeyPath}-missing-{Guid.NewGuid():N}", "DisableRhinoMCP"), Is.False);
    }

    [Test]
    public void MissingValue_InExistingKey_IsNotDisabled() =>
        WithScratchKey(key => key.SetValue("Other", "1"), path => Assert.That(Read(path, "DisableRhinoMCP"), Is.False));

    [Test]
    public void OpenDenied_FailsClosed()
    {
        Assert.That(MachinePolicy.IsDisabled(() => throw new SecurityException("denied"), "DisableRhinoMCP"), Is.True);
        Assert.That(MachinePolicy.IsDisabled(() => throw new UnauthorizedAccessException("denied"), "DisableRhinoMCP"), Is.True);
        Assert.That(MachinePolicy.IsDisabled(() => throw new IOException("unreadable"), "DisableRhinoMCP"), Is.True);
    }

    [Test]
    public void RegistryString_OneTurnsOff_ZeroDoesNot() => WithScratchKey(
        key =>
        {
            key.SetValue("On", "1");
            key.SetValue("Off", "0");
            key.SetValue("Empty", "");
        },
        path =>
        {
            Assert.That(Read(path, "On"), Is.True);
            Assert.That(Read(path, "Off"), Is.False);
            Assert.That(Read(path, "Empty"), Is.True);
        });

    [Test]
    public void RegistryQword_NonZeroTurnsOff_ZeroDoesNot() => WithScratchKey(
        key =>
        {
            key.SetValue("On", 1L, RegistryValueKind.QWord);
            key.SetValue("Off", 0L, RegistryValueKind.QWord);
        },
        path =>
        {
            Assert.That(Read(path, "On"), Is.True);
            Assert.That(Read(path, "Off"), Is.False);
        });

    [Test]
    public void RegistryDword_NonZeroTurnsOff_ZeroDoesNot() => WithScratchKey(
        key =>
        {
            key.SetValue("On", 1, RegistryValueKind.DWord);
            key.SetValue("Off", 0, RegistryValueKind.DWord);
        },
        path =>
        {
            Assert.That(Read(path, "On"), Is.True);
            Assert.That(Read(path, "Off"), Is.False);
        });

    [Test]
    public void RegistryBinary_FailsClosed() => WithScratchKey(
        key => key.SetValue("Binary", new byte[] { 0 }, RegistryValueKind.Binary),
        path => Assert.That(Read(path, "Binary"), Is.True));

    // A REG_EXPAND_SZ is read as stored: "%VAR%" starts with '%', so it turns the feature off even when
    // this user's environment would expand it to "0".
    [Test]
    public void RegistryExpandString_IsNotExpanded()
    {
        const string variable = "RH100462_MACHINE_POLICY_TEST";
        string? previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "0");
        try
        {
            WithScratchKey(
                key => key.SetValue("Expand", $"%{variable}%", RegistryValueKind.ExpandString),
                path => Assert.That(Read(path, "Expand"), Is.True));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Test]
    public void ExpandStringLiteral_TurnsOff() =>
        Assert.That(MachinePolicy.IsDisabledValue("%SOMEVAR%"), Is.True);

    [Test]
    public void MissingValue_IsNotDisabled() =>
        Assert.That(MachinePolicy.IsDisabledValue(null), Is.False);

    [TestCase("1")]
    [TestCase("yes")]
    [TestCase("True")]
    [TestCase("")]
    [TestCase(" 0")]
    public void String_TurnsOff(string value) =>
        Assert.That(MachinePolicy.IsDisabledValue(value), Is.True);

    [TestCase("0")]
    [TestCase("no")]
    [TestCase("No")]
    [TestCase("false")]
    [TestCase("False")]
    [TestCase("f")]
    [TestCase("N")]
    public void String_StartingWithZeroNoOrFalse_IsNotDisabled(string value) =>
        Assert.That(MachinePolicy.IsDisabledValue(value), Is.False);

    [Test]
    public void Dword_NonZeroTurnsOff_ZeroDoesNot()
    {
        Assert.That(MachinePolicy.IsDisabledValue(1), Is.True);
        Assert.That(MachinePolicy.IsDisabledValue(-1), Is.True);
        Assert.That(MachinePolicy.IsDisabledValue(0), Is.False);
    }

    [Test]
    public void Qword_NonZeroTurnsOff_ZeroDoesNot()
    {
        Assert.That(MachinePolicy.IsDisabledValue(1L), Is.True);
        Assert.That(MachinePolicy.IsDisabledValue(0L), Is.False);
    }

    [Test]
    public void OtherTypes_FailClosed()
    {
        Assert.That(MachinePolicy.IsDisabledValue(new byte[] { 0 }), Is.True);
        Assert.That(MachinePolicy.IsDisabledValue(new[] { "0" }), Is.True);
    }

    // Only reads HKLM; whatever this machine has, the call must not throw.
    [Test]
    public void IsDisabled_ReadsWithoutThrowing() =>
        Assert.DoesNotThrow(() => MachinePolicy.IsDisabled("RH-100462-NoSuchValue"));

    [Test]
    public void IsDisabled_MissingValue_IsNotDisabled() =>
        Assert.That(MachinePolicy.IsDisabled("RH-100462-NoSuchValue"), Is.False);
}
#pragma warning restore CA1416
