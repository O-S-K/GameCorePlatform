#if UNITY_IOS && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AOT;
using UnityEngine;

namespace GameCore.Platforms.GameCenter
{
    /// <summary>Calls Plugins/iOS/GameCoreGameKit.mm, which answers on the main thread.</summary>
    internal static class GameKitBridge
    {
        private delegate void Reply(int request, string json, string error);

        [DllImport("__Internal")]
        private static extern void GameCoreGameKit(int request, string method, string text, int a, int b, byte[] data, int length, Reply reply);

        private static readonly Dictionary<int, Action<string, string>> s_Waiting = new();
        private static int s_LastRequest;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register() =>
            PlatformService.Providers.Add(settings => settings.UseGameCenter ? new GameCenterPlatform(Call) : null);

        private static void Call(string method, string text, int a, int b, byte[] data, Action<string, string> done)
        {
            int request = ++s_LastRequest;
            s_Waiting[request] = done;
            GameCoreGameKit(request, method, text, a, b, data, data?.Length ?? 0, OnReply);
        }

        [MonoPInvokeCallback(typeof(Reply))]
        private static void OnReply(int request, string json, string error)
        {
            if (!s_Waiting.Remove(request, out var done)) return;
            // An exception must not reach the native code.
            try { done(json, error); }
            catch (Exception ex) { Debug.LogException(ex); }
        }
    }
}
#endif
