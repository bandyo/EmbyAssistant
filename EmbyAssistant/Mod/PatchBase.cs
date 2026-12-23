using HarmonyLib;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace EmbyAssistant.Mod
{
    public abstract class PatchBase
    {
        protected readonly ILogger Logger;
        protected readonly Harmony Harmony;

        public string PatchName => GetType().Name;
        public bool IsSupported { get; protected set; } = true;
        public bool IsPatched { get; protected set; }
        public string LastStatusMessage { get; protected set; } = "Not initialized";

        private readonly List<(MethodBase Original, MethodInfo Patch)> _appliedPatches = new List<(MethodBase, MethodInfo)>();

        protected PatchBase(Harmony harmony)
        {
            Harmony = harmony;
            Logger = Plugin.Instance?.Logger;
        }

        public void Initialize()
        {
            try
            {
                OnInitialize();
            }
            catch (Exception ex)
            {
                IsSupported = false;
                LastStatusMessage = $"Init error: {ex.Message}";
                Logger?.Warn("[Mod:{0}] Init failed: {1}", PatchName, ex.Message);
            }
        }

        public void Apply()
        {
            if (!IsSupported || IsPatched) return;
            try
            {
                OnApply();
                IsPatched = true;
                LastStatusMessage = "Active";
                Logger?.Info("[Mod:{0}] Applied successfully.", PatchName);
            }
            catch (Exception ex)
            {
                LastStatusMessage = $"Apply error: {ex.Message}";
                Logger?.Warn("[Mod:{0}] Apply failed: {1}", PatchName, ex.Message);
            }
        }

        public void Revert()
        {
            if (!IsPatched) return;
            try
            {
                foreach (var (orig, patch) in _appliedPatches)
                {
                    try { Harmony.Unpatch(orig, patch); } catch { }
                }
                _appliedPatches.Clear();
                OnRevert();
                IsPatched = false;
                LastStatusMessage = "Disabled";
                Logger?.Info("[Mod:{0}] Reverted.", PatchName);
            }
            catch (Exception ex)
            {
                Logger?.Debug("[Mod:{0}] Revert warning: {1}", PatchName, ex.Message);
            }
        }

        protected bool PatchMethod(MethodBase original, MethodInfo prefix = null, MethodInfo postfix = null, MethodInfo transpiler = null)
        {
            if (original == null) return false;
            try
            {
                Harmony.Patch(original,
                    prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                    transpiler: transpiler != null ? new HarmonyMethod(transpiler) : null);

                if (prefix != null) _appliedPatches.Add((original, prefix));
                if (postfix != null) _appliedPatches.Add((original, postfix));
                if (transpiler != null) _appliedPatches.Add((original, transpiler));
                return true;
            }
            catch (Exception ex)
            {
                Logger?.Debug("[Mod:{0}] PatchMethod failed for {1}.{2}: {3}",
                    PatchName, original.DeclaringType?.Name, original.Name, ex.Message);
                return false;
            }
        }

        protected int PatchMethodsByName(Type type, string methodName, BindingFlags flags,
            MethodInfo prefix = null, MethodInfo postfix = null, Func<MethodInfo, bool> filter = null)
        {
            if (type == null || string.IsNullOrEmpty(methodName)) return 0;
            int count = 0;
            foreach (var m in type.GetMethods(flags))
            {
                if (!string.Equals(m.Name, methodName, StringComparison.Ordinal)) continue;
                if (m.IsAbstract || m.ContainsGenericParameters) continue;
                if (filter != null && !filter(m)) continue;
                if (PatchMethod(m, prefix, postfix)) count++;
            }
            return count;
        }

        protected static Type FindEmbyApiType(string simpleTypeName)
        {
            return FindEmbyTypeBySimpleName(simpleTypeName);
        }

        protected static Type FindEmbyType(string assemblyName, string fullTypeName)
        {
            try
            {
                var asm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    ?? Assembly.Load(assemblyName);
                return asm?.GetType(fullTypeName, throwOnError: false);
            }
            catch
            {
                return null;
            }
        }

        protected static Type FindEmbyTypeBySimpleName(string simpleTypeName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var name = asm.GetName().Name;
                if (name == null || (!name.StartsWith("Emby", StringComparison.OrdinalIgnoreCase) &&
                                     !name.StartsWith("MediaBrowser", StringComparison.OrdinalIgnoreCase) &&
                                     !name.StartsWith("MovieDb", StringComparison.OrdinalIgnoreCase) &&
                                     !name.StartsWith("OpenSubtitles", StringComparison.OrdinalIgnoreCase)))
                    continue;

                try
                {
                    var match = asm.GetTypes().FirstOrDefault(t => t.Name == simpleTypeName);
                    if (match != null) return match;
                }
                catch { }
            }
            return null;
        }

        protected abstract void OnInitialize();
        protected abstract void OnApply();
        protected virtual void OnRevert() { }
    }
}
