using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using TiaPortalOpennessInfrastructure.Utils;

namespace TiaPortalVsCode
{
    internal class Program
    {
        private const int AttachTimeoutMs = 5000;
        private const int MaxPrintedMessages = 200;

        static int Main(string[] args)
        {
            var saveBeforeCompile = !args.Any(a => string.Equals(a, "--no-save", StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(a, "/no-save", StringComparison.OrdinalIgnoreCase));
            if (args.Any(a => string.Equals(a, "--save", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(a, "/save", StringComparison.OrdinalIgnoreCase)))
            {
                saveBeforeCompile = true;
            }

            Console.WriteLine("Hello World - TIA Portal Openness Test");
            Console.WriteLine("Goal: Attach to running TIA Portal, compile open project, print results.");
            Console.WriteLine($"Save before compile: {saveBeforeCompile}");
            Console.WriteLine();

            PrintOpennessSecurityPreflight();
            Console.WriteLine();

            object tiaPortal = null;
            try
            {
                var opennessAssembly = TryLoadSiemensEngineeringAssembly();
                if (opennessAssembly == null)
                {
                    Console.Error.WriteLine("Could not load Siemens.Engineering (Openness). Is TIA Portal + Openness installed on this machine?");
                    return 2;
                }

                var tiaPortalType = FindType("Siemens.Engineering.TiaPortal", opennessAssembly);
                if (tiaPortalType == null)
                {
                    Console.Error.WriteLine("Found Siemens.Engineering but could not find Siemens.Engineering.TiaPortal type.");
                    return 3;
                }

                var processes = InvokeStatic(tiaPortalType, "GetProcesses");
                var processList = ToList(processes);

                if (processList.Count == 0)
                {
                    Console.Error.WriteLine("No running TIA Portal processes found (TiaPortal.GetProcesses() returned 0). Open a TIA Portal project first.");
                    return 4;
                }

                Console.WriteLine("Running TIA Portal processes:");
                foreach (var p in processList)
                {
                    var pid = TryGetInt(p, "Id", "ProcessId", "PID");
                    var _projectPath = TryGetString(p, "ProjectPath");
                    Console.WriteLine($"- ProcessId={pid?.ToString() ?? "?"}, ProjectPath={(string.IsNullOrWhiteSpace(_projectPath) ? "<none>" : _projectPath)}");
                }
                Console.WriteLine();

                var selectedProcess = processList
                    .OrderByDescending(p => !string.IsNullOrWhiteSpace(TryGetString(p, "ProjectPath")))
                    .First();

                var selectedPid = TryGetInt(selectedProcess, "Id", "ProcessId", "PID");
                Console.WriteLine($"Attaching to process {selectedPid?.ToString() ?? "?"} ...");

                tiaPortal = InvokeInstance(selectedProcess, "Attach");
                if (tiaPortal == null)
                {
                    if (selectedPid == null)
                    {
                        Console.Error.WriteLine("Attach() returned null and process id could not be determined.");
                        return 5;
                    }

                    var getProcess = tiaPortalType.GetMethod("GetProcess", BindingFlags.Public | BindingFlags.Static);
                    if (getProcess == null)
                    {
                        Console.Error.WriteLine("Could not find TiaPortal.GetProcess(int, int). Attach failed.");
                        return 6;
                    }

                    var process = getProcess.Invoke(null, new object[] { selectedPid.Value, AttachTimeoutMs });
                    if (process == null)
                    {
                        Console.Error.WriteLine("TiaPortal.GetProcess(...) returned null.");
                        return 7;
                    }

                    tiaPortal = InvokeInstance(process, "Attach");
                }

                if (tiaPortal == null)
                {
                    Console.Error.WriteLine("Failed to attach to the selected TIA Portal process.");
                    return 8;
                }

                Console.WriteLine("Attached.");

                var projectsObj = GetProperty(tiaPortal, "Projects");
                var projectList = ToList(projectsObj);
                if (projectList.Count == 0)
                {
                    Console.Error.WriteLine("Attached successfully but no open projects found in TIA Portal instance.");
                    return 9;
                }

                var project = projectList[0];
                var projectName = TryGetString(project, "Name") ?? "<unknown>";
                var projectPath = TryGetString(project, "Path") ?? "<unknown>";
                Console.WriteLine($"Open project: {projectName}");
                Console.WriteLine($"Project path: {projectPath}");
                Console.WriteLine();

                if (saveBeforeCompile)
                {
                    Console.WriteLine("Saving project...");
                    TrySaveProject(project, out var saveMessage);
                    Console.WriteLine(saveMessage);
                    Console.WriteLine();
                }

                Console.WriteLine("Compiling PLC devices...");

                var compilableType = FindType("Siemens.Engineering.Compiler.ICompilable", opennessAssembly)
                                    ?? FindType("Siemens.Engineering.Compiler.ICompilable", null);
                if (compilableType == null)
                {
                    Console.Error.WriteLine("Could not find Siemens.Engineering.Compiler.ICompilable. Openness compiler API not available.");
                    return 10;
                }

                // PLC code errors typically appear when compiling *software* (PlcSoftware), not only hardware/device items.
                var softwareContainerType = FindType("Siemens.Engineering.HW.Features.SoftwareContainer", opennessAssembly)
                                            ?? FindType("Siemens.Engineering.HW.Features.SoftwareContainer", null);

                var allMessages = new List<string>();
                var compiledTargets = 0;
                var totalErrors = 0;
                var totalWarnings = 0;

                var devicesObj = GetProperty(project, "Devices");
                var devices = ToList(devicesObj);
                if (devices.Count == 0)
                {
                    Console.WriteLine("No devices found in project. Nothing to compile.");
                    return 0;
                }

                var visited = new HashSet<int>();
                var visitedSoftware = new HashSet<int>();
                foreach (var device in devices)
                {
                    foreach (var deviceItem in EnumerateDeviceItems(device))
                    {
                        if (deviceItem == null) continue;

                        var key = RuntimeHelpers.GetHashCode(deviceItem);
                        if (!visited.Add(key)) continue;

                        // Only compile PLCs (skip Stationmanager/HMI/etc.).
                        // If SoftwareContainer isn't available, we can't reliably filter, so fall back to compiling all.
                        object plcSoftware = null;
                        if (softwareContainerType != null)
                        {
                            var software = TryGetSoftware(deviceItem, softwareContainerType);
                            if (software == null || !IsPlcSoftware(software))
                            {
                                continue;
                            }

                            plcSoftware = software;
                        }

                        var compiler = TryGetService(deviceItem, compilableType);
                        if (compiler == null) continue;

                        compiledTargets++;
                        var targetName = TryGetString(deviceItem, "Name") ?? TryGetString(deviceItem, "DisplayName") ?? deviceItem.GetType().Name;
                        Console.WriteLine($"- Compile: {targetName}");

                        var compilerResult = InvokeInstance(compiler, "Compile");
                        if (compilerResult == null)
                        {
                            allMessages.Add($"ERROR | {targetName} | Compile returned null result");
                            totalErrors++;
                            continue;
                        }

                        var state = TryGetString(compilerResult, "State") ?? compilerResult.ToString();
                        allMessages.Add($"STATE | {targetName} | {state}");

                        var messagesObj = GetProperty(compilerResult, "Messages");

                        // Prefer official counters from Openness when present; otherwise fall back to best-effort parsing.
                        var errorCountObj = GetProperty(compilerResult, "ErrorCount");
                        var warningCountObj = GetProperty(compilerResult, "WarningCount");

                        var parsedErrors = 0;
                        var parsedWarnings = 0;
                        FlattenCompilerMessages(messagesObj, allMessages, ref parsedErrors, ref parsedWarnings);

                        if (errorCountObj is int resultErrorCount && warningCountObj is int resultWarningCount)
                        {
                            totalErrors += resultErrorCount;
                            totalWarnings += resultWarningCount;
                        }
                        else
                        {
                            totalErrors += parsedErrors;
                            totalWarnings += parsedWarnings;
                        }

                        // Additionally compile the PLC software behind this device item.
                        if (plcSoftware != null)
                        {
                            var swKey = RuntimeHelpers.GetHashCode(plcSoftware);
                            if (visitedSoftware.Add(swKey))
                            {
                                var swCompiler = TryGetService(plcSoftware, compilableType) ?? (HasPublicInstanceMethod(plcSoftware, "Compile") ? plcSoftware : null);
                                if (swCompiler != null)
                                {
                                    compiledTargets++;
                                    var swName = TryGetString(plcSoftware, "Name")
                                                 ?? TryGetString(plcSoftware, "DisplayName")
                                                 ?? plcSoftware.GetType().Name;
                                    Console.WriteLine($"- Compile SW: {swName}");

                                    var swResult = InvokeInstance(swCompiler, "Compile");
                                    if (swResult == null)
                                    {
                                        allMessages.Add($"ERROR | {swName} | Compile returned null result");
                                        totalErrors++;
                                    }
                                    else
                                    {
                                        var swState = TryGetString(swResult, "State") ?? swResult.ToString();
                                        allMessages.Add($"STATE | {swName} | {swState}");

                                        var swMessagesObj = GetProperty(swResult, "Messages");

                                        var swParsedErrors = 0;
                                        var swParsedWarnings = 0;
                                        FlattenCompilerMessages(swMessagesObj, allMessages, ref swParsedErrors, ref swParsedWarnings);

                                        var swErrorCountObj = GetProperty(swResult, "ErrorCount");
                                        var swWarningCountObj = GetProperty(swResult, "WarningCount");
                                        if (swErrorCountObj is int swErrorCount && swWarningCountObj is int swWarningCount)
                                        {
                                            totalErrors += swErrorCount;
                                            totalWarnings += swWarningCount;
                                        }
                                        else
                                        {
                                            totalErrors += swParsedErrors;
                                            totalWarnings += swParsedWarnings;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                Console.WriteLine();
                Console.WriteLine($"Compile targets: {compiledTargets}");
                Console.WriteLine($"Errors: {totalErrors}");
                Console.WriteLine($"Warnings: {totalWarnings}");
                Console.WriteLine();

                Console.WriteLine("Messages:");
                for (var i = 0; i < allMessages.Count && i < MaxPrintedMessages; i++)
                {
                    Console.WriteLine(allMessages[i]);
                }
                if (allMessages.Count > MaxPrintedMessages)
                {
                    Console.WriteLine($"... truncated ({allMessages.Count - MaxPrintedMessages} more)");
                }

                return totalErrors == 0 ? 0 : 20;
            }
            catch (TargetInvocationException tie)
            {
                Console.Error.WriteLine("Openness call failed: " + (tie.InnerException?.Message ?? tie.Message));
                return 100;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Unhandled error: " + ex);
                return 101;
            }
            finally
            {
                try
                {
                    if (tiaPortal != null)
                    {
                        var dispose = tiaPortal.GetType().GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance);
                        dispose?.Invoke(tiaPortal, null);
                    }
                }
                catch
                {
                    // best-effort cleanup
                }
            }
        }

        private static void PrintOpennessSecurityPreflight()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    var isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
                    var inOpennessGroup = IsInRole(identity, "Siemens TIA Openness");

                    Console.WriteLine("Openness security preflight:");
                    Console.WriteLine($"- User: {identity.Name}");
                    Console.WriteLine($"- Elevated (Admin): {isAdmin}");
                    Console.WriteLine($"- In group 'Siemens TIA Openness' (current token): {inOpennessGroup}");

                    if (!inOpennessGroup)
                    {
                        Console.WriteLine("NOTE: Windows group changes do NOT apply to already-running processes.");
                        Console.WriteLine("If you just added your user to 'Siemens TIA Openness', do this:");
                        Console.WriteLine("- Sign out/in (or reboot) so your token includes the group");
                        Console.WriteLine("- Fully close and re-open TIA Portal after that");
                        Console.WriteLine("Also ensure TIA Portal and this test run as the same user and the same elevation level.");
                    }
                }
            }
            catch
            {
                // best-effort only
            }
        }

        private static bool IsInRole(WindowsIdentity identity, string groupName)
        {
            try
            {
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(groupName);
            }
            catch
            {
                return false;
            }
        }

        private static Assembly TryLoadSiemensEngineeringAssembly()
        {
            // 1) If already loaded, reuse it.
            var alreadyLoaded = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "Siemens.Engineering", StringComparison.OrdinalIgnoreCase));
            if (alreadyLoaded != null) return alreadyLoaded;

            // 2) Try by display name.
            try
            {
                return Assembly.Load("Siemens.Engineering");
            }
            catch
            {
                // ignore
            }

            // 3) Use the Openness registry entries to find the PublicAPI DLL path.
            try
            {
                var libraries = OpennessLibraries.GetOpennessLibraries();
                // Prefer newest available PublicAPI version.
                var best = libraries
                    .OrderByDescending(l => l.TiaPortalVersion)
                    .ThenByDescending(l => l.PublicApiVersion)
                    .FirstOrDefault();

                var path = best?.LibraryFilePath;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    return Assembly.LoadFrom(path);
                }
            }
            catch
            {
                // ignore
            }

            return null;
        }

        private static Type FindType(string fullName, Assembly preferred)
        {
            if (preferred != null)
            {
                var t = preferred.GetType(fullName, throwOnError: false);
                if (t != null) return t;
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(fullName, throwOnError: false);
                if (t != null) return t;
            }

            return null;
        }

        private static object InvokeStatic(Type type, string methodName, params object[] args)
        {
            var mi = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static);
            if (mi == null) throw new MissingMethodException(type.FullName, methodName);
            return mi.Invoke(null, args);
        }

        private static object InvokeInstance(object instance, string methodName, params object[] args)
        {
            if (instance == null) return null;
            var mi = instance.GetType().GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
            if (mi == null) return null;
            return mi.Invoke(instance, args);
        }

        private static object GetProperty(object instance, string propertyName)
        {
            if (instance == null) return null;
            var pi = instance.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            return pi?.GetValue(instance);
        }

        private static List<object> ToList(object enumerable)
        {
            var result = new List<object>();
            if (enumerable == null) return result;

            if (enumerable is IEnumerable ie)
            {
                foreach (var item in ie) result.Add(item);
                return result;
            }

            return result;
        }

        private static int? TryGetInt(object obj, params string[] propertyNames)
        {
            foreach (var name in propertyNames)
            {
                var pi = obj?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (pi == null) continue;
                try
                {
                    var value = pi.GetValue(obj);
                    if (value is int i) return i;
                    if (value is long l) return checked((int)l);
                    if (value != null && int.TryParse(value.ToString(), out var parsed)) return parsed;
                }
                catch
                {
                    // ignore
                }
            }
            return null;
        }

        private static string TryGetString(object obj, string propertyName)
        {
            if (obj == null) return null;
            var pi = obj.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (pi == null) return null;
            try
            {
                var v = pi.GetValue(obj);
                if (v == null) return null;
                if (v is string s) return s;

                // Siemens.Engineering sometimes uses rich types (e.g., FileInfo-like) for paths.
                var fullNamePi = v.GetType().GetProperty("FullName", BindingFlags.Public | BindingFlags.Instance);
                if (fullNamePi != null)
                {
                    var full = fullNamePi.GetValue(v) as string;
                    if (!string.IsNullOrWhiteSpace(full)) return full;
                }

                return v.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<object> EnumerateDeviceItems(object device)
        {
            // Device -> DeviceItems -> DeviceItem.DeviceItems ...
            if (device == null) yield break;

            foreach (var root in ToList(GetProperty(device, "DeviceItems")))
            {
                foreach (var item in EnumerateDeviceItemsRecursive(root))
                    yield return item;
            }
        }

        private static IEnumerable<object> EnumerateDeviceItemsRecursive(object deviceItem)
        {
            if (deviceItem == null) yield break;
            yield return deviceItem;

            var children = ToList(GetProperty(deviceItem, "DeviceItems"));
            foreach (var child in children)
            {
                foreach (var sub in EnumerateDeviceItemsRecursive(child))
                    yield return sub;
            }
        }

        private static object TryGetService(object deviceItem, Type serviceType)
        {
            if (deviceItem == null || serviceType == null) return null;

            var methods = deviceItem.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => string.Equals(m.Name, "GetService", StringComparison.Ordinal)
                            && m.IsGenericMethodDefinition
                            && m.GetGenericArguments().Length == 1
                            && m.GetParameters().Length == 0)
                .ToList();

            if (methods.Count == 0) return null;

            foreach (var m in methods)
            {
                try
                {
                    var gm = m.MakeGenericMethod(serviceType);
                    var service = gm.Invoke(deviceItem, null);
                    if (service != null) return service;
                }
                catch
                {
                    // ignore and keep trying
                }
            }

            return null;
        }

        private static void FlattenCompilerMessages(object messagesObj, List<string> output, ref int errors, ref int warnings)
        {
            if (messagesObj == null) return;
            if (!(messagesObj is IEnumerable enumerable)) return;

            foreach (var msg in enumerable)
            {
                if (msg == null) continue;

                var state = TryGetString(msg, "State") ?? "";
                var path = TryGetString(msg, "Path");
                var description = TryGetString(msg, "Description");

                if (!string.IsNullOrWhiteSpace(description))
                {
                    var line = string.IsNullOrWhiteSpace(path)
                        ? $"{state} | {description}"
                        : $"{state} | Path: {path} | {description}";
                    output.Add(line);

                    // Best-effort classification without hard dependency on Siemens.Engineering enums.
                    var normalized = state.Trim().ToLowerInvariant();
                    if (normalized.Contains("error")) errors++;
                    else if (normalized.Contains("warning")) warnings++;
                }

                var nested = GetProperty(msg, "Messages");
                if (nested != null)
                {
                    FlattenCompilerMessages(nested, output, ref errors, ref warnings);
                }
            }
        }

        private static object TryGetSoftware(object deviceItem, Type softwareContainerType)
        {
            if (deviceItem == null || softwareContainerType == null) return null;
            try
            {
                var container = TryGetService(deviceItem, softwareContainerType);
                if (container == null) return null;
                return GetProperty(container, "Software");
            }
            catch
            {
                return null;
            }
        }

        private static bool IsPlcSoftware(object software)
        {
            if (software == null) return false;
            var fullName = software.GetType().FullName ?? "";

            // Typical: Siemens.Engineering.SW.PlcSoftware
            return fullName.Equals("Siemens.Engineering.SW.PlcSoftware", StringComparison.Ordinal)
                   || fullName.EndsWith(".SW.PlcSoftware", StringComparison.Ordinal)
                   || fullName.EndsWith(".PlcSoftware", StringComparison.Ordinal);
        }

        private static bool HasPublicInstanceMethod(object instance, string methodName)
        {
            if (instance == null) return false;
            return instance.GetType().GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance) != null;
        }

        private static bool TrySaveProject(object project, out string message)
        {
            message = "Save: not attempted";
            if (project == null)
            {
                message = "Save: project is null";
                return false;
            }

            try
            {
                var saveMi = project.GetType().GetMethod("Save", BindingFlags.Public | BindingFlags.Instance);
                if (saveMi == null)
                {
                    message = "Save: Project.Save() method not found";
                    return false;
                }

                saveMi.Invoke(project, null);
                message = "Save: OK";
                return true;
            }
            catch (TargetInvocationException tie)
            {
                message = "Save: failed - " + (tie.InnerException?.Message ?? tie.Message);
                return false;
            }
            catch (Exception ex)
            {
                message = "Save: failed - " + ex.Message;
                return false;
            }
        }
    }
}
