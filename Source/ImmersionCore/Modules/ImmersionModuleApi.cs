using System;
using System.Collections.Generic;
using CH4AcKO3.ImmersionCore.Profiling;
using CH4AcKO3.ImmersionCore.Vfx;
using Verse;

namespace CH4AcKO3.ImmersionCore.Modules
{
    public enum ImmersionModuleCategory : byte
    {
        Audio = 0,
        Lighting = 1,
        HeatAndSteam = 2,
        SmokeAndWeather = 3,
        ShaderAndReflection = 4,
        Custom = 5
    }

    public delegate void ImmersionModuleFrameHandler(Map map, in WeatherAtmosphere atmo, CellRect viewRect, float simDt);

    /// <summary>
    /// Register audio and VFX packs here so players can toggle each pack independently.
    /// </summary>
    public interface IImmersionModule
    {
        string ModuleId { get; }
        string DisplayName { get; }
        ImmersionModuleCategory Category { get; }
        bool DefaultEnabled { get; }
        void OnFrame(Map map, in WeatherAtmosphere atmo, CellRect viewRect, float simDt);
        void OnClear();
    }

    public sealed class SimpleImmersionModule : IImmersionModule
    {
        private readonly ImmersionModuleFrameHandler onFrame;
        private readonly Action onClear;

        public string ModuleId { get; }
        public string DisplayName { get; }
        public string Description { get; init; }
        public ImmersionModuleCategory Category { get; }
        public bool DefaultEnabled { get; }

        public SimpleImmersionModule(
            string moduleId,
            string displayName,
            ImmersionModuleCategory category,
            bool defaultEnabled = true,
            ImmersionModuleFrameHandler onFrame = null,
            Action onClear = null)
        {
            ModuleId = moduleId;
            DisplayName = string.IsNullOrEmpty(displayName) ? moduleId : displayName;
            Category = category;
            DefaultEnabled = defaultEnabled;
            this.onFrame = onFrame;
            this.onClear = onClear;
        }

        internal bool HasFrameHandler => onFrame != null;

        public void OnFrame(Map map, in WeatherAtmosphere atmo, CellRect viewRect, float simDt)
        {
            onFrame?.Invoke(map, in atmo, viewRect, simDt);
        }

        public void OnClear()
        {
            onClear?.Invoke();
        }
    }

    /// <summary>
    /// Zero-GC registry managing modular ImmersionCore feature packs and per-module enable toggles.
    /// </summary>
    public static class ImmersionModuleRegistry
    {
        private static readonly List<IImmersionModule> Modules = new(16);
        private static readonly Dictionary<string, IImmersionModule> ModuleById = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> ModuleProfHandles = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> FaultedModuleIds = new(StringComparer.OrdinalIgnoreCase);

        internal static bool HasFrameHandlers { get; private set; }
        public static IReadOnlyList<IImmersionModule> AllModules => Modules;

        public static void Register(IImmersionModule module)
        {
            if (module == null || string.IsNullOrWhiteSpace(module.ModuleId))
            {
                return;
            }
            if (ModuleById.ContainsKey(module.ModuleId))
            {
                return;
            }
            ModuleById[module.ModuleId] = module;
            ModuleProfHandles[module.ModuleId] = ImmersionProfiler.RegisterScope(
                "module." + module.ModuleId,
                module.DisplayName,
                ProfileDomain.EffectPack);
            Modules.Add(module);
            HasFrameHandlers |= module is not SimpleImmersionModule { HasFrameHandler: false };
        }

        public static bool IsFaulted(string moduleId)
        {
            return !string.IsNullOrWhiteSpace(moduleId) && FaultedModuleIds.Contains(moduleId);
        }

        public static void ResetFaultedModules()
        {
            FaultedModuleIds.Clear();
        }

        public static bool IsEnabled(string moduleId)
        {
            if (string.IsNullOrWhiteSpace(moduleId))
            {
                return false;
            }
            List<string> disabled = ImmersionCoreMod.Settings?.disabledModuleIds;
            if (ContainsIgnoreCase(disabled, moduleId))
            {
                return false;
            }
            List<string> enabled = ImmersionCoreMod.Settings?.enabledModuleIds;
            if (ContainsIgnoreCase(enabled, moduleId))
            {
                return true;
            }
            if (ModuleById.TryGetValue(moduleId, out IImmersionModule mod))
            {
                return mod.DefaultEnabled;
            }
            return true;
        }

        public static void SetEnabled(string moduleId, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(moduleId) || ImmersionCoreMod.Settings == null)
            {
                return;
            }
            List<string> disabled = ImmersionCoreMod.Settings.disabledModuleIds ??= new List<string>();
            List<string> enabledList = ImmersionCoreMod.Settings.enabledModuleIds ??= new List<string>();
            RemoveIgnoreCase(disabled, moduleId);
            RemoveIgnoreCase(enabledList, moduleId);
            if (enabled)
            {
                enabledList.Add(moduleId);
            }
            else
            {
                disabled.Add(moduleId);
            }
        }

        internal static void TickFrame(Map map, in WeatherAtmosphere atmo, CellRect viewRect, float simDt)
        {
            if (map == null || Modules.Count == 0)
            {
                return;
            }
            for (int i = 0; i < Modules.Count; i++)
            {
                IImmersionModule m = Modules[i];
                if (m == null || !IsEnabled(m.ModuleId) || FaultedModuleIds.Contains(m.ModuleId))
                {
                    continue;
                }
                ModuleProfHandles.TryGetValue(m.ModuleId, out int pHandle);
                long t0 = ImmersionProfiler.Begin();
                try
                {
                    m.OnFrame(map, in atmo, viewRect, simDt);
                    ImmersionProfiler.End(pHandle, t0);
                }
                catch (Exception ex)
                {
                    ImmersionProfiler.End(pHandle, t0);
                    ImmersionProfiler.RecordFault(pHandle);
                    FaultedModuleIds.Add(m.ModuleId);
                    Log.Warning($"[ImmersionCore] Module '{m.ModuleId}' paused after frame exception: {ex.Message}");
                }
            }
        }

        internal static void ClearAll()
        {
            for (int i = 0; i < Modules.Count; i++)
            {
                try
                {
                    Modules[i].OnClear();
                }
                catch (Exception ex)
                {
                    Log.Warning($"[ImmersionCore] Module '{Modules[i].ModuleId}' failed to clear: {ex.Message}");
                }
            }
        }

        private static void RemoveIgnoreCase(List<string> list, string target)
        {
            if (list == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (string.Equals(list[i], target, StringComparison.OrdinalIgnoreCase))
                {
                    list.RemoveAt(i);
                }
            }
        }

        private static bool ContainsIgnoreCase(List<string> list, string target)
        {
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], target, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
