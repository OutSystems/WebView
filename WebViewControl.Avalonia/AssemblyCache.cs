using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace WebViewControl {

     internal class AssemblyCache {

        private object SyncRoot { get; } = new object();

        // We now allow to load multiple versions of the same assembly, which means that resource urls can
        // (optionally) specify the version. We don't force the version to be specified to maintain backwards
        // compatibility, and thus for each assembly name we two entries in the dictionary: with and without a version.
        // Note that no guarantee is provided about which version is resolved if there are multiple loaded assemblies
        // with the same name and no specific version is provided.
        // This, consumer apps are encouraged to include the version in the resource url
        private IDictionary<(string AssemblyName, Version AssemblyVersion), Assembly> assemblies;
        
        private bool newAssembliesLoaded = true;

        internal Assembly ResolveResourceAssembly(Uri resourceUrl, bool failOnMissingAssembly) {
            if (assemblies == null) {
                lock (SyncRoot) {
                    if (assemblies == null) {
                        assemblies = new Dictionary<(string, Version), Assembly>();
                        AppDomain.CurrentDomain.AssemblyLoad += delegate { newAssembliesLoaded = true; };
                    }
                }
            }

            var (assemblyName, assemblyVersion) = ResourceUrl.GetEmbeddedResourceAssemblyNameAndVersion(resourceUrl);
            var assembly = GetAssemblyByNameAndVersion(assemblyName, assemblyVersion);

            if (assembly == null) {
                if (newAssembliesLoaded) {
                    lock (SyncRoot) {
                        if (newAssembliesLoaded) {
                            // add loaded assemblies to cache
                            newAssembliesLoaded = false;
                            foreach (var domainAssembly in AppDomain.CurrentDomain.GetAssemblies()) {
                                AddOrReplace(domainAssembly);
                            }
                        }
                    }
                }

                assembly = GetAssemblyByNameAndVersion(assemblyName, assemblyVersion);
                if (assembly == null) {
                    try {
                        // try loading the assembly from a file named AssemblyName.dll (or AssemblyName-AssemblyVersion.dll if
                        // a version was provided), in the folder of the application and nowhere else: the url comes from a page
                        if (TryGetAssemblyPath(AppDomain.CurrentDomain.BaseDirectory, assemblyName, assemblyVersion, out var assemblyPath)) {
                            assembly = AssemblyLoader.LoadAssembly(assemblyPath);
                        }
                    } catch (IOException) { 
                        // ignore
                    }

                    if (assembly != null) {
                        lock (SyncRoot) {
                            AddOrReplace(assembly);
                        }
                    }
                }
            }

            if (failOnMissingAssembly && assembly == null) {
                throw new InvalidOperationException("Could not find assembly for: " + resourceUrl);
            }
            return assembly;
        }

        /// <summary>
        /// The file of an assembly that is looked for in the folder of the application. The name comes from the url of a resource, so from
        /// whatever page the view shows: only a plain assembly name is accepted (not a path: <see cref="Path.Combine(string, string)"/> drops
        /// the folder when the second part is an absolute one), and the file has to be directly in the folder.
        /// </summary>
        internal static bool TryGetAssemblyPath(string baseDirectory, string assemblyName, Version assemblyVersion, out string assemblyPath) {
            assemblyPath = null;
            if (string.IsNullOrEmpty(baseDirectory) || !IsPlainAssemblyName(assemblyName)) {
                return false;
            }

            var fileName = $"{assemblyName}{(assemblyVersion == null ? "" : $"-{assemblyVersion}")}.dll";
            var folder = Path.GetFullPath(baseDirectory);
            var path = Path.GetFullPath(Path.Combine(folder, fileName));
            // (the folder of the file has to be the one of the application, whatever the platform does with the characters of the name)
            if (!string.Equals(Path.GetDirectoryName(path), folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.Ordinal)) {
                return false;
            }

            assemblyPath = path;
            return true;
        }

        private static bool IsPlainAssemblyName(string name) {
            if (string.IsNullOrEmpty(name) || name.Length > 200 || name.Contains("..")) {
                return false;
            }
            foreach (var character in name) {
                if (!char.IsLetterOrDigit(character) && character != '.' && character != '_') {
                    return false;
                }
            }
            return true;
        }

        private void AddOrReplace(Assembly assembly) {
            var identity = assembly.GetName();
            var assemblyName = identity.Name;
            if (assemblyName == null) {
                return;
            }

            // add two entries, with and without the version.
            // for the null-version entry, keep the assembly with the highest version
            var version = identity.Version;
            if (!assemblies.TryGetValue((assemblyName, null), out var nullVersionAssembly) ||
                (nullVersionAssembly.GetName().Version is { } previousVersion && previousVersion < version)) {
                assemblies[(assemblyName, null)] = assembly;
            }
            assemblies[(assemblyName, version)] = assembly;
        }

        private Assembly GetAssemblyByNameAndVersion(string assemblyName, Version assemblyVersion) {
            lock (SyncRoot) {
                assemblies.TryGetValue((assemblyName, assemblyVersion), out var assembly);
                return assembly;
            }
        }
    }
}