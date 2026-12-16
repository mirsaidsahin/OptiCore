using Microsoft.Win32;
using OptiCore.Engine.Platform;

namespace OptiCore.Tests;

public class PolicyKeyCleanupTests
{
    [Fact]
    public void Undo_removes_policy_keys_it_left_empty_but_not_the_policies_key_or_keys_with_content()
    {
        string root = @"HKCU\Software\OptiCoreTest-" + Guid.NewGuid().ToString("N");
        string policies = root + @"\Policies";
        try
        {
            using (var k = Reg.Create(policies + @"\Vendor\Product")) k.SetValue("Setting", 1, RegistryValueKind.DWord);
            using (var k = Reg.Create(policies + @"\Other")) k.SetValue("Keep", 1, RegistryValueKind.DWord);

            RegState.Write(policies + @"\Vendor\Product", "Setting", new() { ["exists"] = "0" }, RegistryView.Registry64);

            using (var gone = Reg.Open(policies + @"\Vendor")) Assert.Null(gone);
            using (var kept = Reg.Open(policies + @"\Other")) Assert.NotNull(kept);
            using (var pol = Reg.Open(policies)) Assert.NotNull(pol);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root[5..], throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Keys_outside_a_policies_path_are_never_pruned()
    {
        string root = @"HKCU\Software\OptiCoreTest-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var k = Reg.Create(root + @"\Clsid\Thing")) k.SetValue("Value", 1, RegistryValueKind.DWord);
            RegState.Write(root + @"\Clsid\Thing", "Value", new() { ["exists"] = "0" }, RegistryView.Registry64);
            using var still = Reg.Open(root + @"\Clsid\Thing");
            Assert.NotNull(still);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root[5..], throwOnMissingSubKey: false);
        }
    }
}
