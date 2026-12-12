// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for more information.

namespace Xunit.Harness
{
    using System;
    using System.Collections.Generic;
    using System.Collections.Immutable;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.Setup.Configuration;
    using Microsoft.Win32;
    using DTE = EnvDTE.DTE;
    using File = System.IO.File;
    using Path = System.IO.Path;

    internal sealed class VisualStudioInstanceFactory : MarshalByRefObject, IDisposable
    {
        private const int ReportTimeMinute = 5;
        private static readonly TimeSpan ReportTimeInterval = TimeSpan.FromMinutes(ReportTimeMinute);
        private static readonly Dictionary<Version, Assembly> _installerAssemblies = new Dictionary<Version, Assembly>();

        /// <summary>
        /// Upper bound on a single bootstrap child process (VSIXInstaller, or one of the
        /// <c>devenv.exe /clearcache</c>, <c>/updateconfiguration</c>, <c>/resetsettings</c>
        /// invocations).
        /// </summary>
        /// <remarks>
        /// These were unbounded <see cref="Process.WaitForExit()"/> calls. Bootstrap emits no test
        /// events, so vstest's blame collector counts all of it as inactivity — one wedged child
        /// was indistinguishable from every child merely being slow, and both surfaced as a
        /// 12-minute hang dump with zero tests run. Sized so a phase that is simply slow on a cold
        /// runner still completes: the whole bootstrap is normally 6-10 minutes across five phases.
        /// </remarks>
        private static readonly TimeSpan BootstrapPhaseTimeout = TimeSpan.FromMinutes(4);

        /// <summary>
        /// Upper bound on waiting for a freshly launched devenv to publish its DTE in the running
        /// object table. Exceeding it means the IDE is wedged or dead rather than slow, and is
        /// recovered by killing and relaunching it once.
        /// </summary>
        private static readonly TimeSpan DteHandshakeTimeout = TimeSpan.FromMinutes(4);

        /// <summary>
        /// Upper bound on re-acquiring the DTE for an instance the harness is about to reuse. The
        /// process is known to be running and previously answered, so a short ceiling is enough;
        /// blowing it means the IDE wedged during the preceding test collection.
        /// </summary>
        private static readonly TimeSpan DteReacquireTimeout = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How long to wait for Windows to reap a bootstrap process the harness has just killed.
        /// </summary>
        private static readonly TimeSpan KilledProcessReapTimeout = TimeSpan.FromSeconds(20);

        /// <summary>
        /// Pause after a killed process has been reaped, before the phase is attempted again.
        /// </summary>
        /// <remarks>
        /// A killed process keeps its file handles until the OS has finished tearing it down, and
        /// VSIXInstaller is killed mid-way through writing extension files. Retrying immediately
        /// fails with <c>ERROR_SHARING_VIOLATION</c> (0x80070020) within seconds — observed on
        /// AvaloniaUI.DeveloperSuite run 31375966237, where the retry died in 5 seconds and only
        /// the outer attempt loop's full re-bootstrap recovered the run.
        /// </remarks>
        private static readonly TimeSpan PostKillSettleDelay = TimeSpan.FromSeconds(10);

        private readonly bool _leaveRunning;

        /// <summary>
        /// The instance that has already been launched by this factory and can be reused.
        /// </summary>
        private VisualStudioInstance? _currentlyRunningInstance;

        private bool _hasCurrentlyActiveContext;

        public VisualStudioInstanceFactory(bool leaveRunning = false)
        {
            if (Process.GetCurrentProcess().ProcessName != "devenv")
            {
                AppDomain.CurrentDomain.AssemblyResolve += AssemblyResolveHandler;
            }

            _leaveRunning = leaveRunning;
        }

        // This looks like it is pointless (since we are returning an assembly that is already loaded) but it is actually required.
        // The BinaryFormatter, when invoking 'HandleReturnMessage', will end up attempting to call 'BinaryAssemblyInfo.GetAssembly()',
        // which will itself attempt to call 'Assembly.Load()' using the full name of the assembly for the type that is being deserialized.
        // Depending on the manner in which the assembly was originally loaded, this may end up actually trying to load the assembly a second
        // time and it can fail if the standard assembly resolution logic fails. This ensures that we 'succeed' this secondary load by returning
        // the assembly that is already loaded.
        internal static Assembly? AssemblyResolveHandler(object sender, ResolveEventArgs eventArgs)
        {
            Debug.WriteLine($"'{eventArgs.RequestingAssembly}' is attempting to resolve '{eventArgs.Name}'");
            var resolvedAssembly = AppDomain.CurrentDomain.GetAssemblies().Where((assembly) => assembly.FullName.Equals(eventArgs.Name)).SingleOrDefault();

            if (resolvedAssembly != null)
            {
                Debug.WriteLine("The assembly was already loaded!");
            }

            // Support resolving embedded assemblies
            using (var assemblyStream = typeof(VisualStudioInstanceFactory).Assembly.GetManifestResourceStream(new AssemblyName(eventArgs.Name).Name + ".dll"))
            using (var memoryStream = new MemoryStream())
            {
                if (assemblyStream != null)
                {
                    assemblyStream.CopyTo(memoryStream);
                    return Assembly.Load(memoryStream.ToArray());
                }
            }

            return resolvedAssembly;
        }

        /// <summary>
        /// Returns a <see cref="VisualStudioInstanceContext"/>, starting a new instance of Visual Studio if necessary.
        /// </summary>
        public async Task<VisualStudioInstanceContext> GetNewOrUsedInstanceAsync(Version version, string? rootSuffix, ImmutableDictionary<string, string> environmentVariables, ImmutableList<string> extensionFiles, ImmutableHashSet<string> requiredPackageIds)
        {
            ThrowExceptionIfAlreadyHasActiveContext();

            bool shouldStartNewInstance = ShouldStartNewInstance(version, requiredPackageIds);
            await UpdateCurrentlyRunningInstanceAsync(version, rootSuffix, environmentVariables, extensionFiles, requiredPackageIds, shouldStartNewInstance).ConfigureAwait(false);

            return new VisualStudioInstanceContext(_currentlyRunningInstance!, this);
        }

        internal void NotifyCurrentInstanceContextDisposed(bool canReuse)
        {
            ThrowExceptionIfAlreadyHasActiveContext();

            _hasCurrentlyActiveContext = false;

            if (!canReuse)
            {
                _currentlyRunningInstance?.Close();
                _currentlyRunningInstance = null;
            }
        }

        private bool ShouldStartNewInstance(Version version, ImmutableHashSet<string> requiredPackageIds)
        {
            // We need to start a new instance if:
            //  * The current instance does not exist -or-
            //  * The current instance is not the correct version -or-
            //  * The current instance does not support all the required packages -or-
            //  * The current instance is no longer running
            return _currentlyRunningInstance == null
                || !IsInstallForVersion(_currentlyRunningInstance.InstallationPath, version, requiredPackageIds)
                || (!requiredPackageIds.All(id => _currentlyRunningInstance.SupportedPackageIds.Contains(id)))
                || !_currentlyRunningInstance.IsRunning;
        }

        /// <summary>
        /// Returns whether <paramref name="installationPath"/> is the install a new instance for
        /// <paramref name="version"/> would use. Several installs can share a major version.
        /// </summary>
        private static bool IsInstallForVersion(string installationPath, Version version, ImmutableHashSet<string> requiredPackageIds)
        {
            try
            {
                var expected = LocateVisualStudioInstance(version, requiredPackageIds).Item1;
                return NormalizeInstallationPath(expected).Equals(NormalizeInstallationPath(installationPath), StringComparison.OrdinalIgnoreCase);
            }
            catch (PlatformNotSupportedException)
            {
                // Starting a new instance reports the missing install.
                return false;
            }
        }

        private static string NormalizeInstallationPath(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        /// <summary>
        /// Returns whether an install with version <paramref name="installed"/> can run tests that
        /// request <paramref name="requested"/>. A requested version with a non-zero minor version
        /// (for example 18.11) only matches installs with that minor version.
        /// </summary>
        internal static bool SatisfiesVersion(Version installed, Version requested)
        {
            return installed.Major == requested.Major
                && installed >= requested
                && (requested.Minor == 0 || installed.Minor == requested.Minor);
        }

        private static ImmutableHashSet<string> GetPrereleaseInstallationPaths()
        {
            var paths = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var instance in EnumerateVisualStudioInstancesViaInstaller())
            {
                if (instance is ISetupInstanceCatalog catalog && catalog.IsPrerelease())
                {
                    paths.Add(NormalizeInstallationPath(instance.GetInstallationPath()));
                }
            }

            return paths.ToImmutable();
        }

        private void ThrowExceptionIfAlreadyHasActiveContext()
        {
            if (_hasCurrentlyActiveContext)
            {
                throw new Exception($"The previous integration test failed to call {nameof(VisualStudioInstanceContext)}.{nameof(Dispose)}. Ensure that test does that to ensure the Visual Studio instance is correctly cleaned up.");
            }
        }

        /// <summary>
        /// Starts up a new <see cref="VisualStudioInstance"/>, shutting down any instances that are already running.
        /// </summary>
        private async Task UpdateCurrentlyRunningInstanceAsync(Version version, string? rootSuffix, ImmutableDictionary<string, string> environmentVariables, ImmutableList<string> extensionFiles, ImmutableHashSet<string> requiredPackageIds, bool shouldStartNewInstance)
        {
            Process hostProcess;
            DTE dte;
            Version actualVersion;
            ImmutableHashSet<string> supportedPackageIds;
            string installationPath;
            string instanceId;

            if (shouldStartNewInstance)
            {
                // We are starting a new instance, so ensure we close the currently running instance, if it exists
                _currentlyRunningInstance?.Close();
                _currentlyRunningInstance = null;

                var instance = LocateVisualStudioInstance(version, requiredPackageIds);
                supportedPackageIds = instance.Item3;
                installationPath = instance.Item1;
                actualVersion = instance.Item2;
                instanceId = instance.Item5;

                var endWithTestProcess = !_leaveRunning;
                hostProcess = await StartNewVisualStudioProcessAsync(installationPath, version, rootSuffix, environmentVariables, extensionFiles, instanceId, endWithTestProcess).ConfigureAwait(true);

                // We wait until the DTE instance is up before we're good. If it never appears the
                // IDE is wedged or dead rather than slow, so kill it and launch once more — a
                // silent wedge here otherwise consumes the entire blame-hang budget without a
                // single test having run.
                var handshake = await WaitForDteWithRelaunchAsync(
                    hostProcess,
                    () => StartNewVisualStudioProcessAsync(installationPath, version, rootSuffix, environmentVariables, extensionFiles, instanceId, endWithTestProcess)).ConfigureAwait(true);
                hostProcess = handshake.HostProcess;
                dte = handshake.Dte;
            }
            else
            {
                // We are going to reuse the currently running instance, so ensure that we grab the host Process and Dte
                // before cleaning up any hooks or remoting services created by the previous instance. We will then
                // create a new VisualStudioInstance from the previous to ensure that everything is in a 'clean' state.
                //
                // We create a new DTE instance in the current context since the COM object could have been separated
                // from its RCW during the previous test.
                Debug.Assert(_currentlyRunningInstance != null, "Assertion failed: _currentlyRunningInstance != null");

                hostProcess = _currentlyRunningInstance!.HostProcess;

                // Bounded: this instance already answered once, so a stall here means it wedged
                // during the preceding test collection. Failing fast lets the assembly runner's
                // retry loop tear it down and start a clean instance, instead of going silent
                // until the blame collector aborts the whole run.
                dte = await IntegrationHelper.WaitForNotNullAsync(
                    () => IntegrationHelper.TryLocateDteForProcess(hostProcess),
                    DteReacquireTimeout,
                    hostProcess,
                    $"DTE for reused devenv (PID {hostProcess.Id})").ConfigureAwait(true);
                actualVersion = _currentlyRunningInstance.Version;
                supportedPackageIds = _currentlyRunningInstance.SupportedPackageIds;
                installationPath = _currentlyRunningInstance.InstallationPath;

                _currentlyRunningInstance.Close(exitHostProcess: false);
            }

            try
            {
                _currentlyRunningInstance = new VisualStudioInstance(hostProcess, dte, actualVersion, supportedPackageIds, installationPath);
            }
            catch when (shouldStartNewInstance)
            {
                // Nothing references the new process yet, so nothing else would close it.
                TryKillProcess(hostProcess);
                throw;
            }

            if (shouldStartNewInstance)
            {
                var harnessAssemblyDirectory = Path.GetDirectoryName(typeof(VisualStudioInstanceFactory).Assembly.CodeBase);
                if (harnessAssemblyDirectory.StartsWith("file:"))
                {
                    harnessAssemblyDirectory = new Uri(harnessAssemblyDirectory).LocalPath;
                }

                _currentlyRunningInstance.AddCodeBaseDirectory(harnessAssemblyDirectory);
            }
        }

        internal static IEnumerable<Tuple<string, Version, ImmutableHashSet<string>, InstanceState, string>> EnumerateVisualStudioInstances()
        {
            foreach (ISetupInstance2 result in EnumerateVisualStudioInstancesViaInstaller())
            {
                var productDir = Path.GetFullPath(result.GetInstallationPath());
                var version = Version.Parse(result.GetInstallationVersion());
                var supportedPackageIds = ImmutableHashSet.CreateRange(result.GetPackages().Select(package => package.GetId()));
                var instanceId = result.GetInstanceId();
                yield return Tuple.Create(productDir, version, supportedPackageIds, result.GetState(), instanceId);
            }
        }

        private static IEnumerable<ISetupInstance> EnumerateVisualStudioInstancesViaInstaller()
        {
            var setupConfiguration = new SetupConfiguration();

            var instanceEnumerator = setupConfiguration.EnumAllInstances();
            var instances = new ISetupInstance[3];

            instanceEnumerator.Next(instances.Length, instances, out var instancesFetched);

            do
            {
                for (var index = 0; index < instancesFetched; index++)
                {
                    yield return instances[index];
                }

                instanceEnumerator.Next(instances.Length, instances, out instancesFetched);
            }
            while (instancesFetched != 0);
        }

        private static Tuple<string, Version, ImmutableHashSet<string>, InstanceState, string> LocateVisualStudioInstance(Version version, ImmutableHashSet<string> requiredPackageIds)
        {
            var vsInstallDir = Environment.GetEnvironmentVariable("__UNITTESTEXPLORER_VSINSTALLPATH__")
                ?? Environment.GetEnvironmentVariable("VSAPPIDDIR");
            if (vsInstallDir != null)
            {
                vsInstallDir = Path.GetFullPath(Path.Combine(vsInstallDir, @"..\.."));
            }
            else
            {
                vsInstallDir = Environment.GetEnvironmentVariable("VSInstallDir");
            }

            var haveVsInstallDir = !string.IsNullOrEmpty(vsInstallDir);
            if (haveVsInstallDir)
            {
                // Only use vsInstallDir if its version is compatible with the desired test version
                vsInstallDir = Path.GetFullPath(vsInstallDir);
                vsInstallDir = vsInstallDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                var candidateInstance = EnumerateVisualStudioInstances().FirstOrDefault(instance =>
                {
                    var installationPath = instance.Item1;
                    installationPath = Path.GetFullPath(installationPath);
                    installationPath = installationPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return installationPath.Equals(vsInstallDir, StringComparison.OrdinalIgnoreCase);
                });

                if (candidateInstance == null || !SatisfiesVersion(candidateInstance.Item2, version))
                {
                    vsInstallDir = null;
                    haveVsInstallDir = false;
                }
                else
                {
                    Debug.WriteLine($"An environment variable named 'VSInstallDir' (or equivalent) was found, adding this to the specified requirements. (VSInstallDir: {vsInstallDir})");
                }
            }

            // Prefer release-channel installs, then the newest version, as `vswhere -latest` does.
            // The build deploys the extension under test to that install.
            var prereleasePaths = GetPrereleaseInstallationPaths();
            var instances = EnumerateVisualStudioInstances().Where((instance) =>
            {
                var isMatch = true;
                {
                    isMatch &= SatisfiesVersion(instance.Item2, version);

                    if (haveVsInstallDir && version.Major >= 15)
                    {
                        var installationPath = instance.Item1;
                        installationPath = Path.GetFullPath(installationPath);
                        installationPath = installationPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        isMatch &= installationPath.Equals(vsInstallDir, StringComparison.OrdinalIgnoreCase);
                    }
                }

                return isMatch;
            })
            .OrderBy(instance => prereleasePaths.Contains(NormalizeInstallationPath(instance.Item1)))
            .ThenByDescending(instance => instance.Item2);

            var instanceFoundWithInvalidState = false;

            foreach (var instance in instances)
            {
                var packages = instance.Item3.Where(package => requiredPackageIds.Contains(package));
                if (packages.Count() != requiredPackageIds.Count())
                {
                    continue;
                }

                const InstanceState minimumRequiredState = InstanceState.Local | InstanceState.Registered;

                var state = instance.Item4;

                if ((state & minimumRequiredState) == minimumRequiredState)
                {
                    return instance;
                }

                Debug.WriteLine($"An instance matching the specified requirements but had an invalid state. (State: {state})");
                instanceFoundWithInvalidState = true;
            }

            throw new PlatformNotSupportedException(instanceFoundWithInvalidState ?
                                "An instance matching the specified requirements was found but it was in an invalid state." :
                                "There were no instances of Visual Studio found that match the specified requirements.");
        }

        /// <summary>
        /// Waits for <paramref name="hostProcess"/> to publish its DTE, and on failure kills it and
        /// relaunches once via <paramref name="relaunch"/> before giving up.
        /// </summary>
        /// <returns>The process that answered and its DTE — not necessarily the process passed in,
        /// since a relaunch replaces it.</returns>
        /// <remarks>Returns a class rather than a tuple because this file is also compiled into the
        /// Legacy harness, whose target framework predates <c>System.ValueTuple</c>.</remarks>
        private static async Task<DteHandshakeResult> WaitForDteWithRelaunchAsync(Process hostProcess, Func<Task<Process>> relaunch)
        {
            for (var attempt = 1; ; attempt++)
            {
                DataCollectionService.RecordHarnessPhase($"dte-handshake: waiting for devenv (PID {hostProcess.Id}), attempt {attempt} of 2");

                try
                {
                    var dte = await IntegrationHelper.WaitForNotNullAsync(
                        () => IntegrationHelper.TryLocateDteForProcess(hostProcess),
                        DteHandshakeTimeout,
                        hostProcess,
                        $"DTE for devenv (PID {hostProcess.Id})").ConfigureAwait(true);

                    DataCollectionService.RecordHarnessPhase($"dte-handshake: devenv (PID {hostProcess.Id}) ready");
                    return new DteHandshakeResult(hostProcess, dte);
                }
                catch (Exception e) when (e is TimeoutException or InvalidOperationException)
                {
                    DataCollectionService.RecordHarnessPhase($"dte-handshake: FAILED for devenv (PID {hostProcess.Id}) — {e.Message}");

                    if (attempt >= 2)
                    {
                        TryKillProcess(hostProcess);
                        throw;
                    }

                    // Capture what the desktop looked like before tearing the wedged IDE down: a
                    // modal dialog (crash prompt, licence prompt, first-run notice) blocking startup
                    // is invisible in every other artifact.
                    DataCollectionService.TryCaptureScreenshot($"dte-handshake-failure-{hostProcess.Id}");
                    IntegrationHelper.KillProcess(hostProcess);

                    DataCollectionService.RecordHarnessPhase("dte-handshake: relaunching devenv after failed handshake");
                    hostProcess = await relaunch().ConfigureAwait(true);
                }
            }
        }

        /// <summary>Kills a devenv that failed to start, without hiding the startup failure.</summary>
        private static void TryKillProcess(Process process)
        {
            try
            {
                IntegrationHelper.KillProcess(process);
            }
            catch (Exception e)
            {
                DataCollectionService.RecordHarnessPhase($"devenv-launch: could not kill devenv (PID {process.Id}) after a failed start — {e.GetType().Name}: {e.Message}");
            }
        }

        /// <summary>
        /// Runs a bootstrap child process to completion under <see cref="BootstrapPhaseTimeout"/>,
        /// recording how long it took. On timeout the process is screenshotted, killed, and started
        /// once more; a second timeout throws so the phase is named in the failure rather than
        /// disappearing into a blame hang dump.
        /// </summary>
        /// <param name="phase">Phase name used for logging and screenshot folders.</param>
        /// <param name="start">Starts the process. Called again for the retry.</param>
        private static void RunBootstrapPhase(string phase, Func<Process> start)
        {
            for (var attempt = 1; ; attempt++)
            {
                DataCollectionService.RecordHarnessPhase($"{phase}: starting (attempt {attempt} of 2)");
                var stopwatch = Stopwatch.StartNew();

                using var process = start();
                if (WaitForBootstrapProcessExit(process, phase, BootstrapPhaseTimeout))
                {
                    DataCollectionService.RecordHarnessPhase($"{phase}: completed in {stopwatch.Elapsed:mm\\:ss} with exit code {process.ExitCode}");
                    return;
                }

                DataCollectionService.RecordHarnessPhase($"{phase}: TIMED OUT after {stopwatch.Elapsed:mm\\:ss} (limit {BootstrapPhaseTimeout.TotalMinutes:0.#}m)");
                DataCollectionService.TryCaptureScreenshot($"{phase}-timeout");
                KillAndSettle(process, phase);

                if (attempt >= 2)
                {
                    throw new TimeoutException(
                        $"Visual Studio bootstrap phase '{phase}' did not complete within {BootstrapPhaseTimeout.TotalMinutes:0.#} minute(s) on either attempt. " +
                        "The instance was killed after each attempt; see bootstrap-timeline.log and the screenshots alongside it.");
                }
            }
        }

        /// <summary>
        /// Runs VSIXInstaller for a single extension under <see cref="BootstrapPhaseTimeout"/>,
        /// retrying once if it wedges. VSIXInstaller is re-runnable (<c>/quiet</c> against the same
        /// hive), so a second attempt is safe and is usually what recovers a run where the first
        /// attempt hit a locked file left by an earlier force-killed devenv.
        /// </summary>
        /// <returns>The exited process together with its still-pending output readers, so the
        /// caller can inspect the exit code and inline the diagnostics on failure.</returns>
        private static VsixInstallResult RunVsixInstaller(
            string vsixInstallerExeFile,
            string arguments,
            string extension,
            string installerLogPath,
            Func<string, bool, string, ProcessStartInfo> createStartInfo)
        {
            var extensionName = Path.GetFileName(extension);

            for (var attempt = 1; ; attempt++)
            {
                DataCollectionService.RecordHarnessPhase($"vsix-install: installing '{extensionName}' (attempt {attempt} of 2)");
                var stopwatch = Stopwatch.StartNew();

                var installProcessStartInfo = createStartInfo(vsixInstallerExeFile, true, arguments);
                installProcessStartInfo.RedirectStandardError = true;
                installProcessStartInfo.RedirectStandardOutput = true;

                var installProcess = Process.Start(installProcessStartInfo);
                var standardErrorAsync = installProcess.StandardError.ReadToEndAsync();
                var standardOutputAsync = installProcess.StandardOutput.ReadToEndAsync();

                if (WaitForBootstrapProcessExit(installProcess, "vsix-install", BootstrapPhaseTimeout))
                {
                    DataCollectionService.RecordHarnessPhase($"vsix-install: '{extensionName}' finished in {stopwatch.Elapsed:mm\\:ss} with exit code {installProcess.ExitCode}");
                    return new VsixInstallResult(installProcess, standardErrorAsync, standardOutputAsync);
                }

                DataCollectionService.RecordHarnessPhase($"vsix-install: TIMED OUT installing '{extensionName}' after {stopwatch.Elapsed:mm\\:ss} (limit {BootstrapPhaseTimeout.TotalMinutes:0.#}m)");
                DataCollectionService.TryCaptureScreenshot("vsix-install-timeout");

                // VSIXInstaller's own log says whether the install work finished before the process
                // stopped responding. That distinction is invisible from the outside and decides
                // whether a timeout here means "install wedged" or "install done, process won't
                // exit" — the latter being what has actually been observed.
                RecordInstallerLogTail(installerLogPath);
                KillAndSettle(installProcess, "vsix-install");

                // The abandoned readers complete (or fault) once the killed process's pipes close;
                // observe them so neither can resurface as an unobserved task exception.
                ObserveFailure(standardErrorAsync);
                ObserveFailure(standardOutputAsync);
                installProcess.Dispose();

                if (attempt >= 2)
                {
                    throw new TimeoutException(
                        $"VSIXInstaller did not finish installing '{extensionName}' within {BootstrapPhaseTimeout.TotalMinutes:0.#} minute(s) on either attempt. " +
                        "See bootstrap-timeline.log and the vsix-install-timeout screenshots alongside it.");
                }
            }
        }

        /// <summary>
        /// Kills a bootstrap process, waits for the OS to reap it, then pauses before the caller
        /// retries the phase.
        /// </summary>
        /// <remarks>
        /// Killing alone is not enough to make a retry viable: the process keeps its file handles
        /// until it is fully torn down, so an immediately re-run VSIXInstaller collides with the
        /// files its predecessor was writing and fails with <c>ERROR_SHARING_VIOLATION</c>.
        /// </remarks>
        private static void KillAndSettle(Process process, string phase)
        {
            try
            {
                IntegrationHelper.KillProcess(process);

                if (!process.WaitForExit((int)KilledProcessReapTimeout.TotalMilliseconds))
                {
                    DataCollectionService.RecordHarnessPhase(
                        $"{phase}: killed process {process.Id} still had not exited after {KilledProcessReapTimeout.TotalSeconds:0}s");
                }
            }
            catch (Exception e)
            {
                DataCollectionService.RecordHarnessPhase($"{phase}: kill failed — {e.GetType().Name}: {e.Message}");
            }

            Thread.Sleep(PostKillSettleDelay);
        }

        /// <summary>
        /// Records the last few lines of VSIXInstaller's own log, so a timeout says whether the
        /// install had already completed.
        /// </summary>
        private static void RecordInstallerLogTail(string installerLogPath, int lineCount = 4)
        {
            try
            {
                if (!File.Exists(installerLogPath))
                {
                    DataCollectionService.RecordHarnessPhase($"vsix-install: no installer log at '{installerLogPath}'");
                    return;
                }

                // The installer still owns this file, so share every access mode it might hold.
                using var stream = new FileStream(installerLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var lines = reader.ReadToEnd()
                    .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

                foreach (var line in lines.Skip(Math.Max(0, lines.Length - lineCount)))
                {
                    DataCollectionService.RecordHarnessPhase($"vsix-install: installer log | {line}");
                }
            }
            catch (Exception e)
            {
                DataCollectionService.RecordHarnessPhase($"vsix-install: could not read installer log — {e.GetType().Name}: {e.Message}");
            }
        }

        /// <summary>Observes a task's exception so an abandoned task can't surface as unobserved.</summary>
        private static void ObserveFailure(Task task)
        {
            _ = task.ContinueWith(
                t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        /// <param name="endWithTestProcess">Whether the instance is ended when the test process
        /// exits, even if the harness never gets to close it.</param>
        private static async Task<Process> StartNewVisualStudioProcessAsync(string installationPath, Version version, string? rootSuffix, ImmutableDictionary<string, string> environmentVariables, ImmutableList<string> extensionFiles, string vsInstanceId, bool endWithTestProcess)
        {
            var vsExeFile = Path.Combine(installationPath, @"Common7\IDE\devenv.exe");
            var vsRegEditExeFile = Path.Combine(installationPath, @"Common7\IDE\VsRegEdit.exe");
            var vsixInstallerExeFile = Path.Combine(installationPath, @"Common7\IDE\VSIXInstaller.exe");

            var temporaryFolder = Path.Combine(Path.GetTempPath(), "vs-extension-testing", Path.GetRandomFileName());
            Assert.False(Directory.Exists(temporaryFolder));
            Directory.CreateDirectory(temporaryFolder);

            var integrationTestServiceExtension = ExtractIntegrationTestServiceExtension(temporaryFolder);
            var extensions = extensionFiles.Add(integrationTestServiceExtension);

            var logDir = DataCollectionService.GetLogDirectory();
            if (!Directory.Exists(logDir))
            {
                Directory.CreateDirectory(logDir);
            }

            var logFileName = $"VSExtensionTestingInstallerLog-{Guid.NewGuid():N}.log";

            try
            {
                var baseArguments = ImmutableArray.Create("/quiet", "/shutdownprocesses", $"/instanceIds:{vsInstanceId}", $"/logFile:{logFileName}");
                if (!string.IsNullOrEmpty(rootSuffix))
                {
                    baseArguments = baseArguments.Add($"/rootSuffix:{rootSuffix}");
                }

                foreach (var extension in extensions)
                {
                    var arguments = string.Join(" ", baseArguments.Add($"\"{extension}\""));
                    Debug.WriteLine($"{vsixInstallerExeFile} {arguments}");

                    var install = RunVsixInstaller(vsixInstallerExeFile, arguments, extension, Path.Combine(Path.GetTempPath(), logFileName), CreateStartInfo);
                    using var installProcess = install.Process;
                    var standardErrorAsync = install.StandardError;
                    var standardOutputAsync = install.StandardOutput;

                    if (installProcess.ExitCode != 0)
                    {
                        var standardError = await standardErrorAsync.ConfigureAwait(true);
                        var standardOutput = await standardOutputAsync.ConfigureAwait(true);

                        var messageBuilder = new StringBuilder();
                        messageBuilder.AppendLine($"VSIX installer failed with exit code: {installProcess.ExitCode} (0x{installProcess.ExitCode:X8}) while installing '{extension}'.");
                        messageBuilder.AppendLine($"Command line: \"{vsixInstallerExeFile}\" {arguments}");
                        messageBuilder.AppendLine();
                        messageBuilder.AppendLine($"Standard Error:");
                        messageBuilder.AppendLine(standardError);
                        messageBuilder.AppendLine();
                        messageBuilder.AppendLine($"Standard Output:");
                        messageBuilder.AppendLine(standardOutput);

                        // VSIXInstaller.exe writes its real diagnostics to the file named by /logFile in %TEMP%.
                        // Inline it so the actual cause shows up in the test output even when the test-host
                        // shadow-copy directory (where the harness later moves it) gets wiped.
                        string? installerLogText = null;
                        var installerLogPath = Path.Combine(Path.GetTempPath(), logFileName);
                        if (File.Exists(installerLogPath))
                        {
                            messageBuilder.AppendLine();
                            messageBuilder.AppendLine($"VSIX installer log ({installerLogPath}):");
                            try
                            {
                                using var logReader = new StreamReader(new FileStream(installerLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                                installerLogText = await logReader.ReadToEndAsync();
                                messageBuilder.AppendLine(installerLogText);
                            }
                            catch (Exception logEx)
                            {
                                messageBuilder.AppendLine($"  (failed to read installer log: {logEx.GetType().Name}: {logEx.Message})");
                            }
                        }
                        else
                        {
                            messageBuilder.AppendLine();
                            messageBuilder.AppendLine($"VSIX installer log not found at '{installerLogPath}'.");
                        }

                        // Surface the additional dd_VSIXInstaller_*.log files VSIXInstaller writes on its own.
                        // They are short (command line only) but include the exact installer binary used.
                        try
                        {
                            var ddLogs = new DirectoryInfo(Path.GetTempPath())
                                .GetFiles("dd_VSIXInstaller_*.log")
                                .OrderByDescending(f => f.LastWriteTimeUtc)
                                .Take(1)
                                .ToArray();
                            foreach (var ddLog in ddLogs)
                            {
                                messageBuilder.AppendLine();
                                messageBuilder.AppendLine($"Most recent dd_VSIXInstaller log ({ddLog.FullName}):");
                                try
                                {
                                    using var ddReader = new StreamReader(new FileStream(ddLog.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                                    messageBuilder.AppendLine(await ddReader.ReadToEndAsync());
                                }
                                catch (Exception ddEx)
                                {
                                    messageBuilder.AppendLine($"  (failed to read dd log: {ddEx.GetType().Name}: {ddEx.Message})");
                                }
                            }
                        }
                        catch
                        {
                            // best-effort only
                        }

                        // Detect the known "strong name validation failed" condition. This commonly happens
                        // on developer machines that have a Visual Studio Canary/Insiders build installed
                        // alongside another SKU, because the shared VSIXInstaller.exe loads
                        // Microsoft.VisualStudio.Interop with mismatched strong-name expectations. Point
                        // developers at the one-time setup script that registers a SkipVerification entry
                        // so VSIXInstaller can proceed.
                        if (LooksLikeStrongNameValidationFailure(installerLogText, standardError, standardOutput))
                        {
                            messageBuilder.AppendLine();
                            messageBuilder.AppendLine("------------------------------------------------------------");
                            messageBuilder.AppendLine("Detected: Visual Studio strong-name validation failure (HRESULT 0x8013141A)");
                            messageBuilder.AppendLine("inside VSIXInstaller.exe. This is a machine-state issue, not a test failure.");
                            messageBuilder.AppendLine();
                            messageBuilder.AppendLine("It typically affects developer machines that have a Visual Studio Canary or");
                            messageBuilder.AppendLine("Insiders build installed side-by-side with another VS SKU.");
                            messageBuilder.AppendLine();
                            messageBuilder.AppendLine("Workaround: run the one-time setup script from an ELEVATED PowerShell prompt:");
                            messageBuilder.AppendLine();
                            messageBuilder.AppendLine("    powershell -ExecutionPolicy Bypass -File build\\Set-DevMachineStrongNameSkip.ps1");
                            messageBuilder.AppendLine();
                            messageBuilder.AppendLine("The script registers a SkipVerification entry for Microsoft.VisualStudio.Interop");
                            messageBuilder.AppendLine("under HKLM\\SOFTWARE\\Microsoft\\StrongName\\Verification (and the Wow6432Node mirror).");
                            messageBuilder.AppendLine("Re-running the integration tests after the script completes should succeed.");
                            messageBuilder.AppendLine("------------------------------------------------------------");
                        }

                        throw new InvalidOperationException(messageBuilder.ToString());
                    }
                }
            }
            finally
            {
                File.Delete(integrationTestServiceExtension);
                Directory.Delete(temporaryFolder, recursive: true);

                // Copy installer log file to log directory
                var installerLog = Path.Combine(Path.GetTempPath(), logFileName);
                if (File.Exists(installerLog))
                {
                    var logDestination = Path.Combine(logDir, logFileName);
                    File.Move(installerLog, logDestination);
                    Debug.WriteLine($"Moved '{installerLog}' to '{logDestination}'.");
                }
                else
                {
                    Debug.WriteLine($"The installer log file '{installerLog}' was not found.");
                }
            }

            if (version.Major >= 16)
            {
                // Make sure the start window doesn't show on launch
                RunBootstrapPhase(
                    "vsregedit",
                    () => Process.Start(CreateStartInfo(vsRegEditExeFile, silent: true, $"set \"{installationPath}\" \"{rootSuffix}\" HKCU General OnEnvironmentStartup dword 10")));
            }

            var vsLaunchArgs = string.Empty;
            if (!string.IsNullOrWhiteSpace(rootSuffix))
            {
                vsLaunchArgs += $"/rootsuffix \"{rootSuffix}\"";
            }

            // BUG: Currently building with /p:DeployExtension=true does not always cause the MEF cache to recompose...
            //      So, run clearcache and updateconfiguration to workaround https://devdiv.visualstudio.com/DevDiv/_workitems?id=385351.
            if (version.Major >= 12)
            {
                RunBootstrapPhase("clearcache", () => Process.Start(CreateStartInfo(vsExeFile, silent: true, $"/clearcache {vsLaunchArgs}")));
            }

            RunBootstrapPhase("updateconfiguration", () => Process.Start(CreateStartInfo(vsExeFile, silent: true, $"/updateconfiguration {vsLaunchArgs}")));

            RunBootstrapPhase("resetsettings", () => Process.Start(CreateStartInfo(vsExeFile, silent: true, $"/resetsettings General.vssettings /command \"File.Exit\" {vsLaunchArgs}")));

            // Make sure we kill any leftover processes spawned by the host
            IntegrationHelper.KillProcess("DbgCLR");
            IntegrationHelper.KillProcess("VsJITDebugger");
            IntegrationHelper.KillProcess("dexplore");

            var process = Process.Start(CreateStartInfo(vsExeFile, silent: false, vsLaunchArgs));
            if (endWithTestProcess)
            {
                VisualStudioProcessJob.Add(process);
            }

            // Run the snapshot collection operation, but don't block on its completion for the actual test execution
            StartPeriodicScreenshotsUntilExit(process, $"devenv{process.Id}");

            DataCollectionService.RecordHarnessPhase($"devenv-launch: launched Visual Studio from '{installationPath}' (PID {process.Id})");

            return process;

            ProcessStartInfo CreateStartInfo(string fileName, bool silent, string arguments)
            {
                var startInfo = new ProcessStartInfo(fileName, arguments) { CreateNoWindow = silent, UseShellExecute = false };
                foreach (var variable in environmentVariables)
                {
                    if (string.IsNullOrEmpty(variable.Value))
                    {
                        startInfo.EnvironmentVariables.Remove(variable.Key);
                    }
                    else
                    {
                        startInfo.EnvironmentVariables[variable.Key] = variable.Value;
                    }
                }

                return startInfo;
            }
        }

        private static string ExtractIntegrationTestServiceExtension(string temporaryFolder)
        {
            var extensionFileName = "Microsoft.VisualStudio.IntegrationTestService.vsix";
            var path = Path.Combine(temporaryFolder, extensionFileName);
            using (var resourceStream = typeof(VisualStudioInstanceFactory).Assembly.GetManifestResourceStream(extensionFileName))
            using (var writerStream = File.Open(path, FileMode.CreateNew, FileAccess.Write))
            {
                resourceStream.CopyTo(writerStream);
            }

            return path;
        }

        /// <summary>
        /// Returns <see langword="true"/> if any of the supplied diagnostic strings carry the well-known
        /// "strong name validation failed" signature that VSIXInstaller.exe surfaces when it cannot load
        /// <c>Microsoft.VisualStudio.Interop</c> on a machine with a side-by-side Visual Studio
        /// Canary/Insiders install.
        /// </summary>
        private static bool LooksLikeStrongNameValidationFailure(string? installerLogText, string? standardError, string? standardOutput)
        {
            return ContainsSignature(installerLogText)
                || ContainsSignature(standardError)
                || ContainsSignature(standardOutput);

            static bool ContainsSignature(string? text)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return false;
                }

                if (text!.IndexOf("0x8013141A", StringComparison.OrdinalIgnoreCase) >= 0
                    || text.IndexOf("Strong name validation failed", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                if (text.IndexOf("Microsoft.VisualStudio.Interop", StringComparison.OrdinalIgnoreCase) >= 0
                    && text.IndexOf("strong name", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Starts periodic screenshots of the desktop for the lifetime of <paramref name="process"/>
        /// without blocking the caller. Used for the IDE itself, which is expected to outlive
        /// bootstrap and run for the whole test session.
        /// </summary>
        private static void StartPeriodicScreenshotsUntilExit(Process process, string commandBeingExecuted)
        {
            _ = Task.Run(() =>
            {
                using var cancellationTokenSource = new CancellationTokenSource();
                try
                {
                    _ = Task.Run(() => TakeScreenShotEveryTimeIntervalAsync(commandBeingExecuted, cancellationTokenSource.Token));
                    process.WaitForExit();
                }
                finally
                {
                    cancellationTokenSource.Cancel();
                }
            });
        }

        /// <summary>
        /// Waits for <paramref name="process"/> to exit, taking a screenshot every
        /// <see cref="ReportTimeInterval"/> while it runs, and giving up after
        /// <paramref name="timeout"/>.
        /// </summary>
        /// <returns><see langword="true"/> if the process exited within the timeout.</returns>
        private static bool WaitForBootstrapProcessExit(Process process, string commandBeingExecuted, TimeSpan timeout)
        {
            using var cancellationTokenSource = new CancellationTokenSource();

            try
            {
                _ = Task.Run(() => TakeScreenShotEveryTimeIntervalAsync(commandBeingExecuted, cancellationTokenSource.Token));
                return process.WaitForExit((int)timeout.TotalMilliseconds);
            }
            finally
            {
                cancellationTokenSource.Cancel();
            }
        }

        /// <summary>
        /// Screenshots the desktop every <see cref="ReportTimeInterval"/> until cancelled. Used for
        /// the long-lived IDE process, whose lifetime is the whole test run.
        /// </summary>
        private static async Task TakeScreenShotEveryTimeIntervalAsync(string commandBeingExecuted, CancellationToken cancellationToken)
        {
            var directory = Path.GetFullPath(DataCollectionService.GetLogDirectory());
            var count = 1;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(ReportTimeInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                ScreenshotService.TakeScreenshot(Path.Combine(directory, commandBeingExecuted, $"_after_{count * ReportTimeMinute}_min.png"));
                count++;
            }
        }

        public void Dispose()
        {
            if (!_leaveRunning)
            {
                _currentlyRunningInstance?.Close();
            }

            _currentlyRunningInstance = null;

            // We want to make sure everybody cleaned up their contexts by the end of everything
            ThrowExceptionIfAlreadyHasActiveContext();

            AppDomain.CurrentDomain.AssemblyResolve -= AssemblyResolveHandler;
        }

        // The life of this object is managed explicitly
        public override object? InitializeLifetimeService()
        {
            return null;
        }

        /// <summary>A devenv process that has published its DTE, paired with that DTE.</summary>
        private sealed class DteHandshakeResult
        {
            public DteHandshakeResult(Process hostProcess, DTE dte)
            {
                HostProcess = hostProcess;
                Dte = dte;
            }

            public Process HostProcess { get; }

            public DTE Dte { get; }
        }

        /// <summary>An exited VSIXInstaller process and its pending output readers.</summary>
        private sealed class VsixInstallResult
        {
            public VsixInstallResult(Process process, Task<string> standardError, Task<string> standardOutput)
            {
                Process = process;
                StandardError = standardError;
                StandardOutput = standardOutput;
            }

            public Process Process { get; }

            public Task<string> StandardError { get; }

            public Task<string> StandardOutput { get; }
        }
    }
}
