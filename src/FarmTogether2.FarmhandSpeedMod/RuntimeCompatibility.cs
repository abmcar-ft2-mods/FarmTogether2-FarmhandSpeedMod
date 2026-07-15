using System;
using System.IO;
using System.Security.Cryptography;

namespace FarmTogether2.FarmhandSpeedMod
{
    internal readonly struct RuntimeCompatibilityResult
    {
        internal RuntimeCompatibilityResult(bool isCompatible, string message)
        {
            IsCompatible = isCompatible;
            Message = message;
        }

        internal bool IsCompatible { get; }
        internal string Message { get; }
    }

    internal static class RuntimeCompatibility
    {
        internal const string SupportedSteamBuild = "24069957";
        internal const string ExpectedGameAssemblySha256 =
            "72b6e96a73b931dafaf96f2fbbb29ac5f1c4723916d5baf6d2e01ace1c703309";
        internal const string ExpectedGlobalMetadataSha256 =
            "b80a90c0681d404cec6f015eae9914c671297912ebf0aad7d8e27c68b7801d2d";

        internal static RuntimeCompatibilityResult VerifyCurrentGame(
            string gameRootPath,
            string gameDataPath)
        {
            return VerifyFiles(
                Path.Combine(gameRootPath, "GameAssembly.dll"),
                Path.Combine(gameDataPath, "il2cpp_data", "Metadata", "global-metadata.dat"),
                ExpectedGameAssemblySha256,
                ExpectedGlobalMetadataSha256);
        }

        internal static RuntimeCompatibilityResult VerifyFiles(
            string gameAssemblyPath,
            string metadataPath,
            string expectedGameAssemblySha256,
            string expectedMetadataSha256)
        {
            RuntimeCompatibilityResult gameAssembly = VerifyFile(
                "GameAssembly.dll",
                gameAssemblyPath,
                expectedGameAssemblySha256);
            if (!gameAssembly.IsCompatible) return gameAssembly;

            RuntimeCompatibilityResult metadata = VerifyFile(
                "global-metadata.dat",
                metadataPath,
                expectedMetadataSha256);
            if (!metadata.IsCompatible) return metadata;

            return new RuntimeCompatibilityResult(
                true,
                $"binary fingerprints match supported Steam build {SupportedSteamBuild}");
        }

        internal static RuntimeCompatibilityResult VerifyFingerprints(
            string gameAssemblySha256,
            string metadataSha256)
        {
            if (!string.Equals(
                    gameAssemblySha256,
                    ExpectedGameAssemblySha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new RuntimeCompatibilityResult(
                    false,
                    $"GameAssembly.dll fingerprint {gameAssemblySha256} does not match supported Steam build {SupportedSteamBuild}");
            }

            if (!string.Equals(
                    metadataSha256,
                    ExpectedGlobalMetadataSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new RuntimeCompatibilityResult(
                    false,
                    $"global-metadata.dat fingerprint {metadataSha256} does not match supported Steam build {SupportedSteamBuild}");
            }

            return new RuntimeCompatibilityResult(
                true,
                $"binary fingerprints match supported Steam build {SupportedSteamBuild}");
        }

        private static RuntimeCompatibilityResult VerifyFile(
            string displayName,
            string path,
            string expectedSha256)
        {
            if (!File.Exists(path))
                return new RuntimeCompatibilityResult(false, $"{displayName} was not found at '{path}'");

            try
            {
                string actualSha256 = ComputeSha256(path);
                if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new RuntimeCompatibilityResult(
                        false,
                        $"{displayName} fingerprint {actualSha256} does not match supported Steam build {SupportedSteamBuild}");
                }
                return new RuntimeCompatibilityResult(true, $"{displayName} fingerprint matches");
            }
            catch (IOException error)
            {
                return ReadFailure(displayName, error);
            }
            catch (UnauthorizedAccessException error)
            {
                return ReadFailure(displayName, error);
            }
            catch (CryptographicException error)
            {
                return ReadFailure(displayName, error);
            }
        }

        private static RuntimeCompatibilityResult ReadFailure(string displayName, Exception error)
        {
            return new RuntimeCompatibilityResult(
                false,
                $"could not fingerprint {displayName}: {error.GetType().Name}: {error.Message}");
        }

        private static string ComputeSha256(string path)
        {
            using SHA256 sha256 = SHA256.Create();
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(sha256.ComputeHash(stream)).ToLowerInvariant();
        }
    }
}
