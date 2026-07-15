using System;
using System.IO;
using Xunit;

namespace FarmTogether2.FarmhandSpeedMod;

public sealed class RuntimeCompatibilityTests
{
    private const string CurrentBuildGameAssemblySha256 =
        "72b6e96a73b931dafaf96f2fbbb29ac5f1c4723916d5baf6d2e01ace1c703309";

    [Fact]
    public void Verified23821227FingerprintsAreAccepted()
    {
        RuntimeCompatibilityResult result = RuntimeCompatibility.VerifyFingerprints(
            RuntimeCompatibility.ExpectedGameAssemblySha256,
            RuntimeCompatibility.ExpectedGlobalMetadataSha256);

        Assert.True(result.IsCompatible, result.Message);
        Assert.Equal("23821227", RuntimeCompatibility.SupportedSteamBuild);
    }

    [Fact]
    public void Verified24069957GameAssemblyFingerprintIsRejected()
    {
        RuntimeCompatibilityResult result = RuntimeCompatibility.VerifyFingerprints(
            CurrentBuildGameAssemblySha256,
            RuntimeCompatibility.ExpectedGlobalMetadataSha256);

        Assert.False(result.IsCompatible);
        Assert.Contains("GameAssembly.dll", result.Message, StringComparison.Ordinal);
        Assert.Contains("23821227", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExactFileFingerprintsAreRequired()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "FarmTogether2.FarmhandSpeedMod.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string gameAssembly = Path.Combine(root, "GameAssembly.dll");
            string metadata = Path.Combine(root, "global-metadata.dat");
            File.WriteAllText(gameAssembly, "changed binary");
            File.WriteAllText(metadata, "changed metadata");

            RuntimeCompatibilityResult result = RuntimeCompatibility.VerifyFiles(
                gameAssembly,
                metadata,
                RuntimeCompatibility.ExpectedGameAssemblySha256,
                RuntimeCompatibility.ExpectedGlobalMetadataSha256);

            Assert.False(result.IsCompatible);
            Assert.Contains("GameAssembly.dll", result.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
