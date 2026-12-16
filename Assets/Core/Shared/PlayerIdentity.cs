using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nebula.Shared
{
    internal sealed class PlayerIdentity
    {
        private readonly Func<CancellationToken, Task<string>> provider;
        private readonly Func<string, CancellationToken, Task<IdentityView>> verify;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private readonly byte[] key;
        private readonly string subject;
        private string verified;
        private bool isMismatched;

        internal PlayerIdentity(string endpoint, string account, byte[] secret,
            Func<CancellationToken, Task<string>> provider, Func<string, CancellationToken, Task<IdentityView>> verify)
        {
            if (string.IsNullOrWhiteSpace(account) || account.Length > 128 || account.Any(char.IsControl))
            {
                throw new ArgumentException("Supply the stable player subject.", nameof(account));
            }
            if (secret == null || secret.Length != 32)
            {
                throw new ArgumentException("Supply a persistent random 32-byte player cache secret.", nameof(secret));
            }
            this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
            this.verify = verify;
            using var sha = SHA256.Create();
            subject = "external:" + BitConverter.ToString(sha.ComputeHash(new UTF8Encoding(false, true).GetBytes(account))).Replace("-", "");
            using var mac = new HMACSHA256(secret);
            key = mac.ComputeHash(Encoding.UTF8.GetBytes("player-v1\n" + endpoint + "\n" + subject));
        }

        internal byte[] Derive(string purpose)
        {
            using var mac = new HMACSHA256(key);
            return mac.ComputeHash(Encoding.UTF8.GetBytes(purpose));
        }

        internal void CheckAccount()
        {
            if (isMismatched)
            {
                throw new InvalidOperationException("Player identity changed. Dispose clients and sign in again.");
            }
        }

        internal void Reject(string token)
        {
            if (verified == token)
            {
                verified = null;
            }
        }

        internal async Task<string> BearerAsync(CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            try
            {
                CheckAccount();
                var token = await provider(ct);
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(token) || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                {
                    throw new InvalidOperationException("Player bearer unavailable.");
                }
                if (token != verified)
                {
                    var me = await verify(token, ct);
                    ct.ThrowIfCancellationRequested();
                    isMismatched = me?.Kind != "Player" || me.SubjectId != subject;
                    CheckAccount();
                    verified = token;
                }
                return token;
            }
            finally
            {
                gate.Release();
            }
        }

        // Proof of a previous /me match only. Never use this to authorize a network request.
        internal async Task<string> BootstrapAsync(string root, CancellationToken ct)
        {
            CheckAccount();
            ct.ThrowIfCancellationRequested();
            var name = BitConverter.ToString(Derive("binding-name")).Replace("-", "");
            var path = Path.Combine(root, "players", name);
            var proof = Derive("verified");
            var file = new FileInfo(path);
            if (file.Exists && file.Length == proof.Length &&
                CryptographicOperations.FixedTimeEquals(proof, File.ReadAllBytes(path)))
            {
                return subject;
            }

            await BearerAsync(ct);
            Directory.CreateDirectory(file.DirectoryName);
            var temp = path + ".tmp";
            try
            {
                File.WriteAllBytes(temp, proof);
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                File.Delete(temp);
            }
            return subject;
        }
    }
}
