[assembly: System.Reflection.AssemblyVersion("6.0.0.0")]
namespace BepInEx.Unity.IL2CPP
{
    public abstract class BasePlugin
    {
        protected BasePlugin() { }
        public BepInEx.Logging.ManualLogSource Log => null;
        public BepInEx.Configuration.ConfigFile Config => null;
        public abstract void Load();
        // BepInEx 6 IL2CPP: adds a Unity component on BepInEx's persistent manager object (registers the type if needed).
        public T AddComponent<T>() where T : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase => null;
    }
}
