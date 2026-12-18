#if UNITY_WEBGL && !UNITY_EDITOR
using System;
using System.Runtime.InteropServices;
using Animo.CouchGames.Net;

namespace Animo.CouchGames
{
    /// <summary>
    /// <see cref="IStarNative"/> in a WebGL build: the web SDK's star in the
    /// page (Plugins/WebGL/CouchGamesStar.jspre), reached through
    /// CouchGamesUnity.jslib. Other players have no star.
    /// </summary>
    internal sealed class CouchGamesWebGlStar : IStarNative
    {
        public string Unavailable() => Take(CGU_StarUnavailable());
        public int Create(string rosterJson, double nowMs) => CGU_StarCreate(rosterJson, nowMs);
        public void Roster(int handle, string rosterJson) => CGU_StarRoster(handle, rosterJson);
        public void Start(int handle) => CGU_StarStart(handle);
        public bool Send(int handle, string peer, string frameJson) => CGU_StarSend(handle, peer, frameJson) != 0;
        public string Connected(int handle) => Take(CGU_StarConnected(handle)) ?? "[]";
        public void Poll(int handle, double nowMs) => CGU_StarPoll(handle, nowMs);
        public void Close(int handle) => CGU_StarClose(handle);
        public void Probe(int id, int timeoutMs) => CGU_StarProbe(id, timeoutMs);
        public string Drain() => Take(CGU_StarDrain());

        private static string Take(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return null;
            var value = Marshal.PtrToStringUTF8(pointer);
            CGU_Free(pointer);
            return value;
        }

        [DllImport("__Internal")] private static extern IntPtr CGU_StarUnavailable();
        [DllImport("__Internal")] private static extern int CGU_StarCreate(string rosterJson, double nowMs);
        [DllImport("__Internal")] private static extern void CGU_StarRoster(int handle, string rosterJson);
        [DllImport("__Internal")] private static extern void CGU_StarStart(int handle);
        [DllImport("__Internal")] private static extern int CGU_StarSend(int handle, string peer, string frameJson);
        [DllImport("__Internal")] private static extern IntPtr CGU_StarConnected(int handle);
        [DllImport("__Internal")] private static extern void CGU_StarPoll(int handle, double nowMs);
        [DllImport("__Internal")] private static extern void CGU_StarClose(int handle);
        [DllImport("__Internal")] private static extern void CGU_StarProbe(int id, int timeoutMs);
        [DllImport("__Internal")] private static extern IntPtr CGU_StarDrain();
        [DllImport("__Internal")] private static extern void CGU_Free(IntPtr pointer);
    }
}
#endif
