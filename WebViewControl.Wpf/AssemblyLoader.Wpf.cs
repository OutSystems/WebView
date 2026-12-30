using System.Reflection;

namespace WebViewControl {

    internal static class AssemblyLoader {

        // loads a second version of an assembly that is already loaded side by side (the default load context refuses it)
        internal static Assembly LoadAssembly(string path) => Assembly.LoadFile(path);

    }
}
