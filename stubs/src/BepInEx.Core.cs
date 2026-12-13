// COMPILE-TIME STUB ONLY. Signatures mirror the member references in Instant Selection 1.0
// (built against the real BepInEx 6 be.793 assemblies). Never shipped.
[assembly: System.Reflection.AssemblyVersion("6.0.0.0")]
namespace BepInEx
{
    [System.AttributeUsage(System.AttributeTargets.Class)]
    public class BepInPlugin : System.Attribute { public BepInPlugin(string GUID, string Name, string Version) { } }
    [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = true)]
    public class BepInIncompatibility : System.Attribute { public BepInIncompatibility(string IncompatibilityGUID) { } }
}
namespace BepInEx.Logging
{
    public class ManualLogSource
    {
        public void LogInfo(object data) { }
        public void LogWarning(object data) { }
        public void LogError(object data) { }
    }
}
namespace BepInEx.Configuration
{
    public class ConfigFile { public ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, string description) => null; }
    public sealed class ConfigEntry<T> { public T Value { get => default; set { } } }
}
