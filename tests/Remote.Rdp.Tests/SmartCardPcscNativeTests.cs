using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VelaShell.Rdp;
using VelaShell.Rdp.Channels;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class SmartCardPcscNativeTests
{
    [TestMethod]
    public void VelaShellRdpAssembly_DoesNotEmitStaticPcscFrameworkModuleReference()
    {
        using var stream = File.OpenRead(typeof(RdpManagedSession).Assembly.Location);
        using var peReader = new PEReader(stream);
        var metadata = peReader.GetMetadataReader();

        var moduleReferences = new List<string>();
        for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.ModuleRef); row++)
        {
            var reference = metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row));
            moduleReferences.Add(metadata.GetString(reference.Name));
        }

        Assert.IsFalse(
            moduleReferences.Any(name => name.Contains("PCSC.framework", StringComparison.OrdinalIgnoreCase)),
            $"Unexpected PCSC.framework ModuleRef in VelaShell.Rdp: {string.Join(", ", moduleReferences)}");
    }

    [TestMethod]
    public void MacPcscLoader_PropagatesDirectLoadResultWithoutTypeInitializationWrapper()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.AreNotEqual(0u, SmartCardPcscNative.Mac.IsValidContext(0));
            return;
        }

        Assert.ThrowsExactly<DllNotFoundException>(() => SmartCardPcscNative.Mac.IsValidContext(0));
        Assert.ThrowsExactly<DllNotFoundException>(() => SmartCardPcscNative.Mac.IsValidContext(0));
    }
}
