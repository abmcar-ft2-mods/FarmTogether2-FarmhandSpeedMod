using System;
using System.IO;
using Xunit;

namespace FarmTogether2.FarmhandSpeedMod;

public sealed class RuntimeCompatibilityTests
{
    private const string PreviousBuildGameAssemblySha256 =
        "f5a611e417f46c60371d27f999e77bcedee4fc00d6062836c9d6682d52535f29";

    [Fact]
    public void Verified26706497FingerprintsAreAccepted()
    {
        RuntimeCompatibilityResult result = RuntimeCompatibility.VerifyFingerprints(
            RuntimeCompatibility.ExpectedGameAssemblySha256,
            RuntimeCompatibility.ExpectedGlobalMetadataSha256);

        Assert.True(result.IsCompatible, result.Message);
        Assert.Equal("26706497", RuntimeCompatibility.SupportedSteamBuild);
    }

    [Fact]
    public void Previous24184988GameAssemblyFingerprintIsRejected()
    {
        RuntimeCompatibilityResult result = RuntimeCompatibility.VerifyFingerprints(
            PreviousBuildGameAssemblySha256,
            RuntimeCompatibility.ExpectedGlobalMetadataSha256);

        Assert.False(result.IsCompatible);
        Assert.Contains("GameAssembly.dll", result.Message, StringComparison.Ordinal);
        Assert.Contains("26706497", result.Message, StringComparison.Ordinal);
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
