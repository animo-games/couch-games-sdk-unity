using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Animo.CouchGames
{
    // The player at this device and their avatar (decision 0099).

    /// <summary>What <see cref="CouchGamesSdk.GetPlayerAsync"/> answers.</summary>
    public sealed class CouchGamesPlayerResult
    {
        public bool Success { get; }

        /// <summary>The platform's explanation of a failure. Empty on a success.</summary>
        public string Message { get; }

        /// <summary>The name the player plays under, or null for a player without an account.</summary>
        public string Name { get; }

        /// <summary>
        /// The player's avatar, a square 128 px PNG address, or null when they
        /// wear none or have no account. Load it with
        /// <see cref="CouchGamesSdk.LoadAvatarAsync"/>.
        /// </summary>
        public string AvatarUrl { get; }

        /// <summary>
        /// The name in their public profile's address,
        /// <c>https://couchgames.com/u/&lt;ProfileUsername&gt;</c>, or null when
        /// they have none.
        /// </summary>
        public string ProfileUsername { get; }

        internal CouchGamesPlayerResult(bool success, string message, string name, string avatarUrl, string profileUsername)
        {
            Success = success;
            Message = message ?? string.Empty;
            Name = TextOrNull(name);
            AvatarUrl = TextOrNull(avatarUrl);
            ProfileUsername = TextOrNull(profileUsername);
        }

        internal static CouchGamesPlayerResult Failed(string message)
        {
            return new CouchGamesPlayerResult(false, message, null, null, null);
        }

        // The three fields arrive whole or not at all: a failure answers them null.
        internal static CouchGamesPlayerResult FromBridge(BridgeResponse message)
        {
            if (message == null)
                return Failed("CouchGames.getPlayer is unavailable");
            if (!message.success)
                return Failed(string.IsNullOrEmpty(message.message) ? message.error : message.message);
            var envelope = ParseEnvelope(message.rawJson);
            if (envelope == null)
                return Failed("The player answer could not be read");
            return new CouchGamesPlayerResult(true, string.Empty, envelope.name, envelope.avatarUrl, envelope.profileUsername);
        }

        private static PlayerEnvelope ParseEnvelope(string rawJson)
        {
            if (string.IsNullOrEmpty(rawJson) || !rawJson.TrimStart().StartsWith("{"))
                return null;
            try
            {
                return JsonUtility.FromJson<PlayerEnvelope>(rawJson);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Couch Games: player answer could not be read: {exception.Message}");
                return null;
            }
        }

        // JsonUtility reads a null string as an empty one; no field is ever empty.
        private static string TextOrNull(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }

    [Serializable]
    internal sealed class PlayerEnvelope
    {
        public string name = "";
        public string avatarUrl = "";
        public string profileUsername = "";
    }

    // Downloads avatars for CouchGamesSdk.LoadAvatarAsync and keeps them by address.
    internal static class CouchGamesAvatars
    {
        private static readonly Dictionary<string, Task<Texture2D>> Textures = new Dictionary<string, Task<Texture2D>>();
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        internal static Task<Texture2D> Load(string url)
        {
            if (string.IsNullOrEmpty(url) ||
                !(url.StartsWith("https://", StringComparison.Ordinal) || url.StartsWith("http://", StringComparison.Ordinal)))
                return Task.FromResult<Texture2D>(null);
            // A texture the game destroyed is downloaded again.
            if (Textures.TryGetValue(url, out var known) && !(known.IsCompleted && known.Result == null))
                return known;
            var download = Download(url);
            Textures[url] = download;
            ForgetIfFailed(url, download);
            return download;
        }

        private static async void ForgetIfFailed(string url, Task<Texture2D> download)
        {
            var texture = await download;
            if (texture == null && Textures.TryGetValue(url, out var held) && held == download)
                Textures.Remove(url);
        }

        private static async Task<Texture2D> Download(string url)
        {
            try
            {
                using (var request = UnityWebRequest.Get(url))
                {
                    request.timeout = CouchGamesSdk.AvatarTimeoutSeconds;
                    var finished = new TaskCompletionSource<bool>();
                    request.SendWebRequest().completed += _ => finished.TrySetResult(true);
                    await finished.Task;
                    if (request.result != UnityWebRequest.Result.Success)
                        return null;
                    var body = request.downloadHandler.data;
                    if (!IsPng(body))
                        return null;
                    var texture = new Texture2D(2, 2);
                    if (texture.LoadImage(body))
                    {
                        // No edge bleed under a round mask.
                        texture.wrapMode = TextureWrapMode.Clamp;
                        return texture;
                    }
                    if (Application.isPlaying)
                        UnityEngine.Object.Destroy(texture);
                    else
                        UnityEngine.Object.DestroyImmediate(texture);
                    return null;
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Couch Games: avatar could not be loaded: {exception.Message}");
                return null;
            }
        }

        private static bool IsPng(byte[] body)
        {
            if (body == null || body.Length < PngSignature.Length)
                return false;
            for (var i = 0; i < PngSignature.Length; i++)
            {
                if (body[i] != PngSignature[i])
                    return false;
            }
            return true;
        }
    }
}
