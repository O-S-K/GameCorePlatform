using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace GameCore.Platforms
{
    /// <summary>Shared by the adapters whose store answers through callbacks.</summary>
    internal static class ProviderTools
    {
        private static readonly TimeSpan s_Timeout = TimeSpan.FromSeconds(15);

        /// <summary>For answers on the main thread that may never come, or come twice.</summary>
        public static async UniTask<T> CallAsync<T>(Action<Action<T>> call, CancellationToken ct, bool waitsForPlayer = false)
        {
            var done = new UniTaskCompletionSource<T>();
            call(result => done.TrySetResult(result));
            var answer = done.Task.AttachExternalCancellation(ct);
            return await (waitsForPlayer ? answer : answer.Timeout(s_Timeout, DelayType.Realtime));
        }

        /// <summary>Only letters, digits and -._~ (all that Google allows). Everything else becomes ~ and its hex code, so names stay different.</summary>
        public static string FileName(string name)
        {
            var file = new StringBuilder(name.Length);
            foreach (byte b in Encoding.UTF8.GetBytes(name))
            {
                char c = (char)b;
                if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.' or '_') file.Append(c);
                else file.Append('~').Append(b.ToString("X2"));
            }
            return file.ToString();
        }

        public static string Hash(byte[] data)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(data));
        }
    }
}
