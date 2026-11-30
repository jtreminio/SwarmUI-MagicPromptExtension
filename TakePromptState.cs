using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Core;

namespace Hartsy.Extensions.MagicPromptExtension;

internal static class TakePromptState
{
    private const string SignatureField = "signature";

    internal static void Sign(JObject pending, string userId)
    {
        pending[SignatureField] = Convert.ToHexString(ComputeSignature(pending, userId, ReadKey(create: true)));
    }

    internal static bool Verify(JObject pending, string userId)
    {
        if (pending?[SignatureField] is not JValue { Type: JTokenType.String, Value: string encoded }
            || encoded.Length != 64)
        {
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromHexString(encoded);
        }
        catch (FormatException)
        {
            return false;
        }
        byte[] key = ReadKey(create: false);
        return key is not null && CryptographicOperations.FixedTimeEquals(signature, ComputeSignature(pending, userId, key));
    }

    private static byte[] ComputeSignature(JObject pending, string userId, byte[] key)
    {
        var unsigned = new JObject(pending.Properties()
            .Where(property => property.Name != SignatureField)
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .Select(property => new JProperty(property.Name, CanonicalValue(property.Value))));
        string value = new JArray(userId, unsigned).ToString(Formatting.None);
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));
    }

    private static JToken CanonicalValue(JToken token) => token switch
    {
        JObject obj => new JObject(obj.Properties().OrderBy(property => property.Name, StringComparer.Ordinal)
            .Select(property => new JProperty(property.Name, CanonicalValue(property.Value)))),
        JArray array => new JArray(array.Select(CanonicalValue)),
        _ => token.DeepClone(),
    };

    private static byte[] ReadKey(bool create)
    {
        string directory = Path.Combine(Program.DataDir, "MagicPrompt");
        string keyPath = Path.Combine(directory, "take-state.key");
        if (!File.Exists(keyPath))
        {
            if (!create)
            {
                return null;
            }
            Directory.CreateDirectory(directory);
            string temporaryPath = Path.Combine(directory, $".take-state-{Guid.NewGuid():N}.tmp");
            try
            {
                FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                using (var temporary = new FileStream(temporaryPath, options))
                {
                    temporary.Write(RandomNumberGenerator.GetBytes(32));
                    temporary.Flush(flushToDisk: true);
                }
                try
                {
                    File.Move(temporaryPath, keyPath);
                }
                catch (IOException) when (File.Exists(keyPath))
                {
                    // Another request created the installation key first.
                }
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
        byte[] key = File.ReadAllBytes(keyPath);
        return key.Length == 32 ? key : throw new IOException("MagicPrompt's interview take key is invalid.");
    }
}
