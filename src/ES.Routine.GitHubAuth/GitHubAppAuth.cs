using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ES.Routine.GitHubAuth
{
    /// <summary>
    /// Mints short-lived GitHub App installation tokens from an App's metadata + private key.
    ///
    /// The private key stays on the engine secrets mount (read-only for the routine manager);
    /// the minted installation token is kept in memory and never put on a routine's tape.
    /// </summary>
    public static class GitHubAppAuth
    {
        static readonly HttpClient Client = new HttpClient();
        static readonly ConcurrentDictionary<string, CachedToken> Cache = new ConcurrentDictionary<string, CachedToken>(StringComparer.Ordinal);

        sealed class CachedToken
        {
            public string Token;
            public DateTimeOffset ExpiresAt;
        }

        public class GitHubAuthException : Exception
        {
            public GitHubAuthException(string message, Exception inner = null) : base(message, inner) { }
        }

        public static string GetInstallationToken(string metadataPath, string privateKeyPath, int timeoutSeconds = 30)
        {
            if (string.IsNullOrWhiteSpace(metadataPath) || string.IsNullOrWhiteSpace(privateKeyPath))
                throw new GitHubAuthException("GitHub App metadata and private key paths are required");

            FileInfo keyInfo = new FileInfo(privateKeyPath);
            string cacheKey = metadataPath + "|" + keyInfo.FullName + "|" + keyInfo.LastWriteTimeUtc.Ticks;

            if (Cache.TryGetValue(cacheKey, out CachedToken cached)
                && cached.Token != null
                && cached.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5))
                return cached.Token;

            long appId;
            long installationId;

            try
            {
                using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(metadataPath)))
                {
                    appId = ReadLong(doc.RootElement, "app_id");
                    installationId = ReadLong(doc.RootElement, "installation_id");
                }
            }
            catch (Exception exc)
            {
                throw new GitHubAuthException("cannot read GitHub App metadata at " + metadataPath + ": " + exc.Message, exc);
            }

            string jwt = CreateJwt(appId, privateKeyPath);
            string url = $"https://api.github.com/app/installations/{installationId}/access_tokens";

            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, url))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.TryAddWithoutValidation("User-Agent", "ecosystem-routine-manager");
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

                using (HttpResponseMessage response = Client.SendAsync(request).GetAwaiter().GetResult())
                {
                    string text = response.Content == null
                        ? string.Empty
                        : response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                    if (!response.IsSuccessStatusCode)
                        throw new GitHubAuthException($"GitHub App token request answered {(int)response.StatusCode}: {Trim(text, 300)}");

                    try
                    {
                        using (JsonDocument doc = JsonDocument.Parse(text))
                        {
                            if (!doc.RootElement.TryGetProperty("token", out JsonElement tokenElement))
                                throw new GitHubAuthException("GitHub App token response has no token");

                            string token = tokenElement.GetString();
                            DateTimeOffset expires = DateTimeOffset.UtcNow.AddMinutes(50);

                            if (doc.RootElement.TryGetProperty("expires_at", out JsonElement expiresElement)
                                && DateTimeOffset.TryParse(expiresElement.GetString(), out DateTimeOffset parsed))
                                expires = parsed;

                            Cache[cacheKey] = new CachedToken() { Token = token, ExpiresAt = expires };
                            return token;
                        }
                    }
                    catch (GitHubAuthException)
                    {
                        throw;
                    }
                    catch (Exception exc)
                    {
                        throw new GitHubAuthException("cannot parse GitHub App token response: " + exc.Message, exc);
                    }
                }
            }
        }

        static long ReadLong(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out JsonElement value))
                throw new InvalidOperationException("missing " + name);

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
                return number;

            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), out long parsed))
                return parsed;

            throw new InvalidOperationException(name + " is not a number");
        }

        static string CreateJwt(long appId, string privateKeyPath)
        {
            string header = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string payload = Base64Url(Encoding.UTF8.GetBytes(
                $"{{\"iat\":{now - 60},\"exp\":{now + 540},\"iss\":\"{appId}\"}}"));
            string unsigned = header + "." + payload;

            using (RSA rsa = RSA.Create())
            {
                rsa.ImportFromPem(File.ReadAllText(privateKeyPath));
                byte[] signature = rsa.SignData(
                    Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                return unsigned + "." + Base64Url(signature);
            }
        }

        static string Base64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        static string Trim(string value, int limit)
            => string.IsNullOrEmpty(value) || value.Length <= limit ? value : value.Substring(0, limit) + "…";
    }
}
