using System;
using System.IO;
using Xunit;

namespace FarmTogether2.FarmhandSpeedMod;

public sealed class RuntimeCompatibilityTests
{
    private const string PreviousBuildGameAssemblySha256 =
        "b2abb55931959cf78bcda22a606359b3344cd952aba05de69df1fd7cbada6e6b";

    [Fact]
    public void Verified24069957FingerprintsAreAccepted()
    {
        RuntimeCompatibilityResult result = RuntimeCompatibility.VerifyFingerprints(
            RuntimeCompatibility.ExpectedGameAssemblySha256,
            RuntimeCompatibility.ExpectedGlobalMetadataSha256);

        Assert.True(result.IsCompatible, result.Message);
        Assert.Equal("24069957", RuntimeCompatibility.SupportedSteamBuild);
    }

    [Fact]
    public void Previous23821227GameAssemblyFingerprintIsRejected()
    {
        RuntimeCompatibilityResult result = RuntimeCompatibility.VerifyFingerprints(
            PreviousBuildGameAssemblySha256,
            RuntimeCompatibility.ExpectedGlobalMetadataSha256);

        Assert.False(result.IsCompatible);
        Assert.Contains("GameAssembly.dll", result.Message, StringComparison.Ordinal);
        Assert.Contains("24069957", result.Message, StringComparison.Ordinal);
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
