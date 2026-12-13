[assembly: System.Reflection.AssemblyVersion("2.10.2.0")]
namespace HarmonyLib
{
    public class Harmony { public static Harmony CreateAndPatchAll(System.Type type, string harmonyInstanceId = null) => null; }
    [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method | System.AttributeTargets.Struct | System.AttributeTargets.Delegate, AllowMultiple = true)]
    public class HarmonyPatch : System.Attribute { public HarmonyPatch(System.Type declaringType, string methodName) { } }
    [System.AttributeUsage(System.AttributeTargets.Method)] public class HarmonyPrefix : System.Attribute { }
    [System.AttributeUsage(System.AttributeTargets.Method)] public class HarmonyPostfix : System.Attribute { }
}
