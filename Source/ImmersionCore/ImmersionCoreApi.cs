using CH4AcKO3.ImmersionCore.Modules;

namespace CH4AcKO3.ImmersionCore
{
    /// <summary>
    /// Public integration facade for audio and VFX modules.
    /// </summary>
    public static class ImmersionCoreApi
    {
        public const int ApiVersion = 2;
        public const string ApiVersionString = "2.0.0";

        public static void RegisterModule(IImmersionModule module)
        {
            ImmersionModuleRegistry.Register(module);
        }

        public static void ResetAllFaults()
        {
            ImmersionModuleRegistry.ResetFaultedModules();
        }
    }
}
