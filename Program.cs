using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Sage.Peachtree.API;
using Sage50Connector.Helpers;
using Sage50Connector.Models.Rutter;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sage50Connector
{
    class ResponseObject
    {
        public string job { get; set; }
        public string platform_entity { get; set; }
        public string type { get; set; }
        public Parameters parameters { get; set; }
        public string job_id { get; set; }
        public object body { get; set; }
        public CreateBody create_body { get; set; }

        /// <summary>Fields to apply, on an UPDATE job.</summary>
        public object update_body { get; set; }
    }

    class CreateBody
    {
        public object data { get; set; }
    }

    class Parameters
    {
        public string updated_at { get; set; }
        public int limit { get; set; }

        /// <summary>
        /// Set by Rutter on follow-up pages: the record id the previous page
        /// stopped at. Null on the first page of a job.
        ///
        /// We echo parameters straight back on every report, and Rutter types
        /// cursor as an optional string — which accepts the key being absent but
        /// rejects an explicit null. Without Ignore, the first page of every job
        /// is rejected with a 500 and nothing ever persists.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string cursor { get; set; }

        /// <summary>The record an ID_FETCH, UPDATE or DELETE job targets.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string platform_id { get; set; }

        /// <summary>Optional transaction date window lower bound (yyyy-MM-dd or ISO 8601), half-open inclusive.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string start_date { get; set; }

        /// <summary>Optional transaction date window upper bound (yyyy-MM-dd or ISO 8601), half-open exclusive.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string end_date { get; set; }

        /// <summary>
        /// Exclusive upper bound for LastSavedAt (QBD-style multi-batch historical).
        /// Deeper batches set this so they do not re-fetch the recent window.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string updated_before { get; set; }

        /// <summary>
        /// When true (side refresh / deepest historical batch), rows with no
        /// LastSavedAt are included. Recent historical windows set false so
        /// untimestamped rows are delivered once in the deep batch.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? include_missing_timestamps { get; set; }
    }

    public class VendorBody
    {
        public string AccountNumber { get; set; }
        public string ID { get; set; }
        public string Name { get; set; }
        public string Email { get; set; }
        public string TaxIDNumber { get; set; }
        public string WebSiteURL { get; set; }
        /*public EntityReference<Account> ExpenseAccountReference { get; set; }*/

    }

    class AccountBody
    {
        public string ID { get; set; }
        public string Description { get; set; }
        public string Classification { get; set; }
        public bool IsInactive { get; set; }
        public EntityReference<Sage.Peachtree.API.Account> Key { get; set; }
    }

    public class Program
    {
        private const string Sage50CapabilitiesHeader = "X-Rutter-Sage50-Capabilities";
        private const string Sage50Capabilities = "fatpipe-reads";
        public static string CompanyName;
        public static string CompanyGuid;
        public static string DatabaseName;
        public static string AccessKey;
        public static string ConnectionId;

        private static ConnectorConfig Config;
        private static bool winFormsInitialized;

        private static void InitializeWinForms()
        {
            if (winFormsInitialized) return;
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
            winFormsInitialized = true;
        }

        /// <summary>
        /// Entry point.
        ///
        ///   --setup ...   provision sage50Config.json and exit
        ///   --headless    run the supervised sync loop with no UI (handy for
        ///                 scripted testing on the VM)
        ///   (no args)     run as a tray application — the normal way a customer
        ///                 runs this, and the reason the exe is a WinExe: a console
        ///                 window has no business appearing on someone's desktop
        /// </summary>
        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length > 0 && string.Equals(args[0], "--diagnose-sdk", StringComparison.OrdinalIgnoreCase))
                return SageSdkDiagnostics.Run();
            if (args.Length > 0 && args[0].StartsWith("rutter-sage50:", StringComparison.OrdinalIgnoreCase))
            {
                StopExistingTrayInstance();
                int setupResult = RunSetupFromUri(args[0]);
                return setupResult == 0 ? RunTray() : setupResult;
            }
            if (args.Length > 0 && string.Equals(args[0], "--setup", StringComparison.OrdinalIgnoreCase))
            {
                return RunSetupAsync(args).GetAwaiter().GetResult();
            }

            bool headless = args.Length > 0
                && (string.Equals(args[0], "--headless", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(args[0], "--console", StringComparison.OrdinalIgnoreCase));

            if (!headless)
            {
                return RunTray();
            }

            return RunSyncLoopHeadless();
        }

        /// <summary>
        /// Signal used by a second launch to surface the running instance's window.
        /// </summary>
        internal const string ShowWindowEventName = @"Local\RutterSage50ConnectorShow";

        /// <summary>
        /// Ask a running instance to shut down cleanly.
        ///
        /// Killing the process instead leaks its Sage connection seat — no handler
        /// runs after TerminateProcess — and a few of those exhaust the licence.
        /// Scripts that restart the connector should signal this and wait.
        /// </summary>
        /// Global\ rather than Local\: Local names are scoped to a logon session,
        /// and the scripts that restart the connector run as SYSTEM in session 0
        /// while the connector runs in the interactive user's session. A Local
        /// name is simply invisible to them.
        internal const string QuitEventName = @"Global\RutterSage50ConnectorQuit";

        /// <summary>
        /// Only one connector may run per machine: two would each hold a Sage
        /// session, and Sage licenses a limited number of concurrent connections.
        /// </summary>
        private static int RunTray()
        {
            bool createdNew;
            using (var single = new System.Threading.Mutex(true, @"Local\RutterSage50Connector", out createdNew))
            {
                if (!createdNew)
                {
                    // Launching it again is how a person asks to see it - the tray
                    // icon is easy to miss behind Windows' overflow chevron. Poke
                    // the instance that is already running and get out of the way.
                    try
                    {
                        using (var show = System.Threading.EventWaitHandle.OpenExisting(ShowWindowEventName))
                        {
                            show.Set();
                        }
                    }
                    catch
                    {
                        System.Windows.Forms.MessageBox.Show(
                            "The Rutter Sage 50 Connector is already running. Look for it in the notification area "
                                + "(click the ^ arrow next to the clock).",
                            "Rutter Sage 50 Connector",
                            System.Windows.Forms.MessageBoxButtons.OK,
                            System.Windows.Forms.MessageBoxIcon.Information);
                    }
                    return 0;
                }

                InitializeWinForms();
                System.Windows.Forms.Application.Run(new Ui.TrayApplicationContext());
                return 0;
            }
        }

        private static int RunHeadless(CancellationToken cancellationToken)
        {
            try
            {
                Config = ConnectorConfig.Load();
                CompanyName = Config.CompanyName;
                CompanyGuid = Config.CompanyGuid;
                DatabaseName = Config.DatabaseName;
                AccessKey = Config.AccessKey;
                ConnectionId = Config.ConnectionId;
            }
            catch (Exception ex)
            {
                WriteToFile("Failed to load connector configuration: " + ex.Message);
                Helpers.SyncStatus.Instance.SetError(
                    "Not set up yet. " + ConnectorConfig.ConfigFilePath + " is missing or incomplete.");
                return 1;
            }

            try
            {
                ConnectionRegistry.EnsureLoaded();
            }
            catch (Exception registryError)
            {
                WriteToFile("Company list could not be loaded: " + registryError.Message);
            }

            InstallSageSessionCleanup();
            Helpers.SyncStatus.Instance.SetCompany(CompanyName);
            Helpers.SyncStatus.Instance.RestoreLastSyncCompleted(
                SyncCompletionStore.TryLoad(ConnectionId, CompanyGuid));
            Helpers.SyncStatus.Instance.SetIdle("Connecting…");

            WriteToFile(
                "Loaded configuration from "
                    + Config.LoadedFromPath
                    + "; CompanyName='"
                    + CompanyName
                    + "'; ConnectionId='"
                    + ConnectionId
                    + "'; AccessKeyLength="
                    + AccessKey.Length
                    + "; ApiBaseUrl="
                    + Config.ApiBaseUrl
            );
            WriteToFile(
                "RuntimeMode="
                    + RuntimeEnvironment.ModeName
                    + "; ExecutablePath='"
                    + RuntimeEnvironment.ExecutablePath
                    + "'; ConnectorVersion="
                    + AppVersion.Release
                    + "; AssemblyVersion="
                    + AppVersion.AssemblyVersionText
            );

            try
            {
                MainAsync(AccessKey, CompanyName, ConnectionId, cancellationToken).GetAwaiter().GetResult();
            }
            finally
            {
                ReleaseSageSession();
            }
            return 0;
        }

        private static int RunSetupFromUri(string setupUri)
        {
            try
            {
                Uri uri = new Uri(setupUri);
                Dictionary<string, string> query = ParseQueryString(uri.Query);
                string token;
                if (!query.TryGetValue("token", out token) || string.IsNullOrWhiteSpace(token))
                {
                    throw new InvalidOperationException("The Sage 50 setup link does not contain a setup token.");
                }
                string apiBaseUrl;
                if (!query.TryGetValue("api_base_url", out apiBaseUrl) || string.IsNullOrWhiteSpace(apiBaseUrl))
                {
                    apiBaseUrl = ConnectorConfig.DefaultApiBaseUrl;
                }

                InitializeWinForms();
                using (var form = new Ui.CompanySelectionForm(token, apiBaseUrl))
                {
                    return form.ShowDialog() == System.Windows.Forms.DialogResult.OK ? 0 : 1;
                }
            }
            catch (Exception ex)
            {
                WriteToFile("Interactive setup failed: " + ex.Message);
                System.Windows.Forms.MessageBox.Show(
                    ex.Message,
                    "Rutter Sage 50 Connector Setup",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Error);
                return 1;
            }
            finally
            {
                ReleaseSageSession();
            }
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in (query ?? string.Empty).TrimStart('?').Split('&'))
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                string[] pair = part.Split(new[] { '=' }, 2);
                string key = Uri.UnescapeDataString(pair[0].Replace("+", " "));
                string value = pair.Length > 1
                    ? Uri.UnescapeDataString(pair[1].Replace("+", " "))
                    : string.Empty;
                values[key] = value;
            }
            return values;
        }

        private static void StopExistingTrayInstance()
        {
            try
            {
                using (var quit = System.Threading.EventWaitHandle.OpenExisting(QuitEventName))
                {
                    quit.Set();
                }
                System.Threading.Thread.Sleep(750);
            }
            catch
            {
                // No existing tray instance is normal on a fresh installation.
            }
        }

        /// <summary>
        /// The sync loop, for hosts that supply their own UI (the tray app) or no
        /// UI at all. Loads config and supervises the sync worker so an unexpected
        /// fault cannot leave a live tray process that no longer polls.
        /// </summary>
        /// <param name="syncNow">
        /// Optional: set by the host to cut a between-poll sleep short, so
        /// "Sync now" does something immediately.
        /// </param>
        public static int RunSyncLoopHeadless(
            ManualResetEventSlim syncNow = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            SyncNowSignal = syncNow;
            int consecutiveWorkerFailures = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (WaitIfCompanySwitchIsHolding(cancellationToken))
                    return 0;

                CancellationTokenSource companyCancellation = null;
                try
                {
                    companyCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    if (!TryBeginCompanyRun(companyCancellation))
                        continue;

                    int result = RunHeadless(companyCancellation.Token);
                    if (cancellationToken.IsCancellationRequested)
                        return result;
                    if (companyCancellation.IsCancellationRequested || IsWorkerHeld())
                    {
                        consecutiveWorkerFailures = 0;
                        continue;
                    }
                    if (result != 0)
                        return result;

                    throw new InvalidOperationException("The sync worker stopped without a shutdown request.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return 0;
                }
                catch (OperationCanceledException)
                {
                    // Company switch cancelled this run at a job boundary.
                    consecutiveWorkerFailures = 0;
                }
                catch (Exception ex)
                {
                    bool switching = IsWorkerHeld()
                        || (companyCancellation != null
                            && companyCancellation.IsCancellationRequested
                            && !cancellationToken.IsCancellationRequested);
                    if (switching)
                    {
                        consecutiveWorkerFailures = 0;
                        ReleaseSageSession();
                        WriteToFile(
                            DateTime.Now
                                + ": Sync worker stopped for a company switch: "
                                + ex.Message);
                    }
                    else
                    {
                        consecutiveWorkerFailures++;
                        ReleaseSageSession();
                        TimeSpan restartDelay = CalculateRetryDelay(consecutiveWorkerFailures);
                        WriteToFile(
                            DateTime.Now
                                + ": Sync worker stopped unexpectedly: "
                                + ex
                                + ". Restarting in "
                                + Math.Ceiling(restartDelay.TotalSeconds)
                                + "s."
                        );
                        Helpers.SyncStatus.Instance.SetOffline(
                            "Sync worker stopped unexpectedly. Restarting in "
                                + Math.Ceiling(restartDelay.TotalSeconds)
                                + " seconds…");
                        try
                        {
                            DelayInterruptible(restartDelay, cancellationToken).GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            return 0;
                        }
                    }
                }
                finally
                {
                    EndCompanyRun(companyCancellation);
                }
            }

            return 0;
        }

        private static readonly object WorkerLifecycleGate = new object();
        private static CancellationTokenSource activeCompanyCancellation;
        private static volatile bool workerHeld;
        private static readonly ManualResetEventSlim workerIdle = new ManualResetEventSlim(true);
        private static readonly ManualResetEventSlim workerRelease = new ManualResetEventSlim(false);

        /// <summary>
        /// Stop the sync worker after the job it is already posting, and wait
        /// until that run has released its Sage session. Returns false if the
        /// job does not finish within <paramref name="timeout"/>.
        /// </summary>
        internal static bool PauseWorkerAtJobBoundary(TimeSpan timeout)
        {
            CancellationTokenSource running;
            workerRelease.Reset();
            lock (WorkerLifecycleGate)
            {
                workerHeld = true;
                running = activeCompanyCancellation;
            }

            try { SyncNowSignal?.Set(); }
            catch (ObjectDisposedException) { }

            if (running != null)
            {
                try { running.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            return workerIdle.Wait(timeout);
        }

        /// <summary>
        /// Lets the supervisor start a worker again. The next run reloads
        /// sage50Config.json, so this must run only after that file and the
        /// in-memory company statics describe the same company.
        /// </summary>
        internal static void ResumeWorkerAfterSwitch()
        {
            try { SyncNowSignal?.Reset(); }
            catch (ObjectDisposedException) { }

            lock (WorkerLifecycleGate)
            {
                workerHeld = false;
            }
            workerRelease.Set();
        }

        private static bool IsWorkerHeld()
        {
            return workerHeld;
        }

        /// <summary>
        /// True when the process itself is shutting down.
        /// </summary>
        private static bool WaitIfCompanySwitchIsHolding(CancellationToken cancellationToken)
        {
            while (IsWorkerHeld() && !cancellationToken.IsCancellationRequested)
            {
                workerIdle.Set();
                int signaled = WaitHandle.WaitAny(new[]
                {
                    workerRelease.WaitHandle,
                    cancellationToken.WaitHandle,
                });
                workerRelease.Reset();
                if (signaled == 1 || cancellationToken.IsCancellationRequested)
                    return true;
            }
            return cancellationToken.IsCancellationRequested;
        }

        private static bool TryBeginCompanyRun(CancellationTokenSource companyCancellation)
        {
            lock (WorkerLifecycleGate)
            {
                if (workerHeld || companyCancellation.IsCancellationRequested)
                    return false;
                activeCompanyCancellation = companyCancellation;
                workerIdle.Reset();
                return true;
            }
        }

        private static void EndCompanyRun(CancellationTokenSource companyCancellation)
        {
            lock (WorkerLifecycleGate)
            {
                if (ReferenceEquals(activeCompanyCancellation, companyCancellation))
                    activeCompanyCancellation = null;
            }
            workerIdle.Set();
            if (companyCancellation != null)
            {
                try { companyCancellation.Dispose(); }
                catch (ObjectDisposedException) { }
            }
        }

        /// <summary>
        /// Forgets every in-memory copy of the active company and connection.
        /// Call only while the sync worker is stopped. The next
        /// <see cref="RunHeadless"/> loads sage50Config.json again.
        ///
        /// Audited statics: Program.Config, CompanyName, CompanyGuid,
        /// DatabaseName, AccessKey, ConnectionId, comAuthorizationRetryRequested,
        /// pendingReport, nextReportedJob.
        /// JobFetchCache and SyncStatus are cleared by the caller. Sage session
        /// company pointers are cleared by Sage50Connector.Shutdown. There is no
        /// separate resolved-company cache; OpenCompany reads the statics above.
        /// </summary>
        internal static void ClearCachedCompanyState()
        {
            Config = null;
            CompanyName = null;
            CompanyGuid = null;
            DatabaseName = null;
            AccessKey = null;
            ConnectionId = null;
            Interlocked.Exchange(ref comAuthorizationRetryRequested, 0);
            pendingReport = null;
            nextReportedJob = null;
        }

        private static ManualResetEventSlim SyncNowSignal;
        private static int comAuthorizationRetryRequested;

        /// <summary>
        /// Called by the tray UI when a customer clicks Check access after a
        /// denied or missing COM prompt. Wake the poll loop, perform the COM
        /// probe, and poll Rutter immediately when the probe succeeds even if
        /// Rutter has not queued another TRANSACTIONS job yet.
        /// </summary>
        public static void RequestComAuthorizationRetry()
        {
            Interlocked.Exchange(
                ref comAuthorizationRetryRequested,
                1);
            SyncNowSignal?.Set();
        }

        /// <summary>
        /// Sleep, but wake early if the user asked for a sync.
        /// </summary>
        private static async Task DelayInterruptible(
            TimeSpan delay,
            CancellationToken cancellationToken)
        {
            var signal = SyncNowSignal;
            if (signal == null)
            {
                await Task.Delay(delay, cancellationToken);
                return;
            }

            bool wasSignaled = await Task.Run(
                () => signal.Wait(delay, cancellationToken),
                cancellationToken);
            if (wasSignaled)
            {
                signal.Reset();
            }
        }

        private static readonly object RetryRandomGate = new object();
        private static readonly Random RetryRandom = new Random();
        private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);

        /// <summary>
        /// 2s, 4s, 8s... capped at five minutes, with +/-20% jitter so many
        /// connectors do not all hit Rutter at once when an outage clears.
        /// </summary>
        internal static TimeSpan CalculateRetryDelay(int consecutiveFailures)
        {
            int exponent = Math.Max(1, Math.Min(consecutiveFailures, 20));
            double baseSeconds = Math.Min(
                MaximumRetryDelay.TotalSeconds,
                Math.Pow(2, exponent));
            double jitter;
            lock (RetryRandomGate)
            {
                jitter = 0.8 + (RetryRandom.NextDouble() * 0.4);
            }
            return TimeSpan.FromSeconds(
                Math.Min(MaximumRetryDelay.TotalSeconds, baseSeconds * jitter));
        }

        private static int sageSessionReleased;

        /// <summary>
        /// Hand the Sage connection back on every exit path the process can
        /// observe: a normal return, Ctrl+C, an unhandled exception, and the
        /// service calling Stop.
        ///
        /// A hard kill (TerminateProcess, Stop-Process -Force, power loss) runs no
        /// handler and still leaks the seat — nothing in-process can fix that.
        /// Recovering from it means restarting the "Sage 50 Connect Service".
        /// </summary>
        private static bool sageCleanupInstalled;

        private static void InstallSageSessionCleanup()
        {
            // A supervisor can start another worker in the same process, so arm
            // the release for this run but only register the handlers once.
            Interlocked.Exchange(ref sageSessionReleased, 0);

            if (sageCleanupInstalled)
            {
                return;
            }
            sageCleanupInstalled = true;

            AppDomain.CurrentDomain.ProcessExit += (s, e) => ReleaseSageSession();
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ReleaseSageSession();
            Console.CancelKeyPress += (s, e) => ReleaseSageSession();
        }

        /// <summary>
        /// Idempotent: the exit paths above overlap, and Sage does not enjoy being
        /// closed twice.
        /// </summary>
        public static void ReleaseSageSession()
        {
            if (Interlocked.Exchange(ref sageSessionReleased, 1) != 0)
            {
                return;
            }

            try
            {
                WriteToFile(DateTime.Now + ": Releasing Sage session.");
                Helpers.Sage50Connector.Instance.Shutdown();
            }
            catch (Exception ex)
            {
                WriteToFile(DateTime.Now + ": Error releasing Sage session: " + ex.Message);
            }
        }

        /// <summary>
        /// Fetches this connection's sage50Config.json from the Rutter backend
        /// (POST /sage-50/save-id) and writes it to the ProgramData config path,
        /// so nobody hand-edits JSON on the machine.
        ///
        /// Usage: Sage50Connector.exe --setup &lt;CompanyName&gt; &lt;OrgId&gt; [ApiBaseUrl]
        ///   CompanyName — the Sage 50 company (e.g. "Bellwether Garden Supply")
        ///   OrgId       — the Rutter organization the connection belongs to
        ///   ApiBaseUrl  — optional; defaults to https://production.rutterapi.com
        /// </summary>
        private static async Task<int> RunSetupAsync(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("Usage: Sage50Connector.exe --setup <CompanyName> <OrgId> [ApiBaseUrl]");
                return 1;
            }

            string companyName = args[1];
            string orgId = args[2];
            string apiBaseUrl = args.Length > 3 && !string.IsNullOrWhiteSpace(args[3])
                ? args[3]
                : ConnectorConfig.DefaultApiBaseUrl;
            string saveIdUrl = apiBaseUrl.TrimEnd('/') + "/sage-50/save-id";

            try
            {
                using (var credentialEnvelope = new ComCredentialProvisioner())
                using (HttpClient client = new HttpClient())
                {
                    var requestBody = new
                    {
                        company_id = companyName,
                        org_id = orgId,
                        com_credential_public_key = credentialEnvelope.PublicKey
                    };

                    var request = new HttpRequestMessage(HttpMethod.Post, saveIdUrl);
                    request.Content = new StringContent(JsonConvert.SerializeObject(requestBody), Encoding.UTF8, "application/json");
                    var response = await client.SendAsync(request);
                    var responseContent = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        WriteToFile("Setup failed. Status code: " + response.StatusCode + ", Response: " + responseContent);
                        return 1;
                    }

                    JObject body = JObject.Parse(responseContent);
                    if (body.Value<bool?>("is_successful") != true)
                    {
                        WriteToFile("Setup failed: " + (body.Value<string>("reason") ?? responseContent));
                        return 1;
                    }

                    JObject sage50Config = body["sage50_config"] as JObject;
                    if (sage50Config == null)
                    {
                        WriteToFile("Setup failed: response did not include sage50_config. Response: " + responseContent);
                        return 1;
                    }

                    var config = ConnectorConfig.SaveAndRegister(
                        companyName,
                        sage50Config.Value<string>("AccessKey"),
                        sage50Config.Value<string>("ConnectionId"),
                        apiBaseUrl
                    );
                    credentialEnvelope.DecryptAndSave(
                        body.Value<string>("com_credential_encrypted"));

                    WriteToFile(
                        "Setup complete. Wrote "
                            + config.LoadedFromPath
                            + "; CompanyName='"
                            + config.CompanyName
                            + "'; ConnectionId='"
                            + config.ConnectionId
                            + "'; AccessKeyLength="
                            + config.AccessKey.Length
                            + "; ApiBaseUrl="
                            + config.ApiBaseUrl
                    );
                    return 0;
                }
            }
            catch (Exception ex)
            {
                WriteToFile("Setup failed with an exception: " + ex.Message);
                return 1;
            }
        }

        /// <summary>
        /// Pause between poll/report cycles. Rutter hands the same job back while it
        /// is still in progress, so a job we cannot complete would otherwise be
        /// retried as fast as the network allows.
        /// </summary>
        private static readonly TimeSpan PollDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan AuthorizationRetryDelay = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan AuthorizationWindowPollDelay = TimeSpan.FromMilliseconds(250);

        /// <summary>How long the connector waits after Rutter reports the queue is empty.</summary>
        private static readonly TimeSpan NoopSleep = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Jobs acknowledged since the previous NOOP. A refresh cycle is that
        /// burst: Rutter keeps serving the hourly batch until the queue is empty.
        /// </summary>
        private static int cycleSucceeded;
        private static int cycleFailed;

        [System.Runtime.InteropServices.DllImport(
            "user32.dll",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string windowName);

        /// <summary>
        /// Authorize Sage once, then continuously poll and service Rutter jobs.
        /// Network failures remain inside this loop; unexpected faults escape to
        /// RunSyncLoopHeadless, which serially starts a replacement worker.
        /// </summary>
        static async Task MainAsync(
            string AccessKey,
            string CompanyName,
            string ConnectionId,
            CancellationToken cancellationToken)
        {
            bool sdkApprovalWasRequired = await WaitForSageAuthorizationAsync(
                CompanyName,
                cancellationToken);
            if (sdkApprovalWasRequired
                || !ComCredentialStore.IsAuthorizationConfirmed(CompanyGuid, CompanyName))
            {
                bool comApproved = await EnsureComAuthorizationForTransactionsAsync(CompanyName);
                if (!comApproved)
                {
                    WriteToFile(
                        DateTime.Now
                            + ": Sage COM transaction access is unavailable. Continuing to poll Rutter; "
                            + "only TRANSACTIONS jobs will fail until transaction access is approved.");
                }
            }
            else
            {
                Helpers.SyncStatus.Instance.SetComAuthorizationGranted();
                WriteToFile(DateTime.Now + ": Using the remembered Sage COM transaction approval.");
            }

            bool firstIteration = true;
            int consecutivePollFailures = 0;
            cycleSucceeded = 0;
            cycleFailed = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool comRetryRequested = Interlocked.Exchange(
                    ref comAuthorizationRetryRequested,
                    0) != 0;

                // A click on Check access means "check, then sync". The signal
                // has already cut the five-minute NOOP sleep short; do not add
                // the ordinary between-poll delay before honoring that request.
                if (!firstIteration && !comRetryRequested)
                {
                    await DelayInterruptible(PollDelay, cancellationToken);
                    // Catch a Check access click that arrived after the first
                    // exchange but while the short poll delay was in progress.
                    comRetryRequested = Interlocked.Exchange(
                        ref comAuthorizationRetryRequested,
                        0) != 0;
                }
                firstIteration = false;

                if (comRetryRequested)
                {
                    bool comApproved = await EnsureComAuthorizationForTransactionsAsync(
                        CompanyName);
                    if (comApproved)
                    {
                        Helpers.SyncStatus.Instance.SetChecking();
                        WriteToFile(
                            DateTime.Now
                                + ": Requested Sage COM access recheck succeeded; polling Rutter immediately.");
                    }
                    else
                    {
                        WriteToFile(
                            DateTime.Now
                                + ": Requested Sage COM access recheck did not succeed; "
                                + "continuing with SDK-backed Rutter jobs.");
                    }
                }

                WriteToFile("###############################--------####################################################################################");
                WriteToFile(DateTime.Now + ": Process Started");
                try
                {
                    // Finish an unacknowledged report before fetching more work.
                    // Replay the exact payload, including write results, without
                    // running Sage mutations or expensive reads again.
                    ResponseObject job = await GetNextJobAsync(AccessKey, cancellationToken);

                    if (job != null)
                    {
                        consecutivePollFailures = 0;
                        switch (job.type)
                        {
                            case "LIST_FETCH":
                                if (job.platform_entity == "TRANSACTIONS"
                                    && !await EnsureComAuthorizationForTransactionsAsync(CompanyName))
                                {
                                    await ReportUnsupportedJob(
                                        job,
                                        AccessKey,
                                        "Sage transaction access is not approved for this company. "
                                            + "Open the configured company in Sage 50, approve Rutter transaction access, "
                                            + "then retry the transaction sync.");
                                    Helpers.SyncStatus.Instance.SetNeedsComAuthorization(
                                        "Open the configured company in Sage 50 and approve Rutter transaction access, then retry the transaction sync.");
                                    break;
                                }
                                await HandleListFetchJob(job, AccessKey, CompanyName);
                                break;
                            case "CREATE":
                                if (job.platform_entity == "VENDORS")
                                {
                                    await HandleCreateVendorJob(job, AccessKey, CompanyName);
                                }
                                else
                                {
                                    await ReportUnsupportedJob(job, AccessKey,
                                        "CREATE is not supported for " + job.platform_entity + ".");
                                }
                                break;

                            case "ID_FETCH":
                                await HandleIdFetchJob(job, AccessKey, CompanyName);
                                break;

                            case "UPDATE":
                                await HandleUpdateVendorJob(job, AccessKey, CompanyName);
                                break;

                            case "DELETE":
                                await HandleDeleteVendorJob(job, AccessKey, CompanyName);
                                break;
                            case "NOOP":
                                WriteToFile(DateTime.Now + ": Received NOOP job, sleeping for 5 minutes.");
                                // The queue is empty, so every entity Rutter enqueued
                                // for this pass has been answered. Idle NOOPs (nothing
                                // was queued) do not move the completion time.
                                CompleteSyncCycle();
                                // Hand the Sage connection back before going to sleep.
                                // Sage licenses a limited number of concurrent
                                // connections, and holding one for five idle minutes
                                // wastes a seat the customer may need — and turns any
                                // crash or kill during that window into a leaked seat.
                                // Reopening costs a few seconds once every 5 minutes.
                                Helpers.Sage50Connector.Instance.Shutdown();
                                Helpers.SyncStatus.Instance.SetNothingRequested(NoopSleep);
                                await DelayInterruptible(NoopSleep, cancellationToken);
                                break;
                            default:
                                // Must report, not just log. An unreported job stays
                                // IN_PROGRESS and Rutter hands it back on every poll
                                // forever.
                                await ReportUnsupportedJob(job, AccessKey,
                                    "Job type '" + job.type + "' is not supported by this connector.");
                                break;
                        }
                    }
                    else
                    {
                        consecutivePollFailures++;
                        if (consecutivePollFailures == 1)
                        {
                            // Do not occupy a limited Sage connection while Rutter or
                            // the network is offline. The next job handler reconnects.
                            Helpers.Sage50Connector.Instance.Shutdown();
                        }

                        TimeSpan backoff = CalculateRetryDelay(consecutivePollFailures);
                        double retrySeconds = Math.Ceiling(backoff.TotalSeconds);
                        Helpers.SyncStatus.Instance.SetOffline(
                            "Cannot reach Rutter. Retry "
                                + consecutivePollFailures
                                + " in "
                                + retrySeconds
                                + " seconds…");
                        WriteToFile(
                            DateTime.Now
                                + ": Poll failed ("
                                + consecutivePollFailures
                                + "); retrying in "
                                + retrySeconds
                                + "s."
                        );
                        await DelayInterruptible(backoff, cancellationToken);
                    }
                }
                catch (ReportDeliveryException ex)
                {
                    consecutivePollFailures++;
                    Helpers.Sage50Connector.Instance.Shutdown();
                    Helpers.SyncStatus.Instance.SetOffline("Report not acknowledged by Rutter. Retrying without reloading Sage…");
                    WriteToFile(DateTime.Now + ": Report delivery failed; retaining the report; invoice reader will restart after Sage reconnects: " + ex.Message);
                    await DelayInterruptible(CalculateRetryDelay(consecutivePollFailures), cancellationToken);
                }
                WriteToFile(DateTime.Now + ": Process Ended.");
                WriteToFile("###################################################################################################################");
            }
        }

        /// <summary>
        /// RequestAccess(Pending) registers one Sage request. Calling it again
        /// every few seconds queues duplicate Third Party Application Access
        /// dialogs when the company next opens. Instead, watch Sage's first
        /// dialog open and close, then recheck exactly once. Check access can
        /// still wake this immediately, and the long fallback handles a missed
        /// or localized window title.
        /// </summary>
        private static async Task WaitForSageApprovalDialogOrRetryAsync(
            CancellationToken cancellationToken)
        {
            await Task.Run(() =>
            {
                bool sawApprovalDialog = false;
                DateTime retryAt = DateTime.UtcNow.Add(AuthorizationRetryDelay);
                while (DateTime.UtcNow < retryAt)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool dialogVisible = FindWindow(null, "Third Party Application Access") != IntPtr.Zero;
                    if (dialogVisible)
                    {
                        sawApprovalDialog = true;
                    }
                    else if (sawApprovalDialog)
                    {
                        WriteToFile(DateTime.Now + ": Sage approval dialog closed; rechecking authorization once.");
                        return;
                    }

                    var signal = SyncNowSignal;
                    if (signal != null
                        && signal.Wait(AuthorizationWindowPollDelay, cancellationToken))
                    {
                        signal.Reset();
                        return;
                    }
                    if (signal == null)
                    {
                        cancellationToken.WaitHandle.WaitOne(AuthorizationWindowPollDelay);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            });
        }

        /// <summary>
        /// Prove that Sage granted this exact executable access before accepting
        /// work from Rutter. APIACCSS.DAT contains requested and granted hashes,
        /// so reading that file cannot distinguish approval; RequestAccess can.
        ///
        /// A new build registers as Pending here without consuming and failing a
        /// queued job. The Sage session is released after every probe so a denied
        /// build cannot cache stale authorization or occupy a licence seat.
        /// </summary>
        private static async Task<bool> WaitForSageAuthorizationAsync(
            string companyName,
            CancellationToken cancellationToken)
        {
            bool approvalWasRequired = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Helpers.SyncStatus.Instance.SetCheckingAuthorization();
                try
                {
                    CompanyIdentifier company = Helpers.CompanyManager.Instance.ResolveConfiguredCompany(
                        companyName, CompanyGuid, DatabaseName);

                    if (company == null)
                    {
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(CompanyGuid)
                            ? "There are no Sage 50 companies named '" + companyName + "'."
                            : "The configured Sage 50 company '" + companyName + "' could not be found by its ID.");
                    }

                    AuthorizationResult result = Helpers.Sage50Connector.Instance.RequestAccessResult(company);
                    WriteToFile(
                        DateTime.Now
                            + ": Sage authorization check for current executable and company '"
                            + companyName
                            + "': "
                            + result);

                    if (result == AuthorizationResult.Granted)
                    {
                        Helpers.SyncStatus.Instance.SetAuthorizationGranted();
                        return approvalWasRequired;
                    }

                    approvalWasRequired = true;
                    Helpers.SyncStatus.Instance.SetNeedsAuthorization();
                }
                catch (Exception ex)
                {
                    WriteToFile(DateTime.Now + ": Sage authorization check failed: " + ex.Message);
                    Helpers.SyncStatus.Instance.SetAuthorizationCheckFailed(
                        "Could not check Sage 50 approval: " + ex.Message);
                }
                finally
                {
                    Helpers.Sage50Connector.Instance.Shutdown();
                }

                await WaitForSageApprovalDialogOrRetryAsync(cancellationToken);
            }
        }

        /// <summary>
        /// The COM General Ledger exporter has its own Sage access handshake.
        /// Startup checks this immediately after the normal SDK grant, but a
        /// denied or unavailable COM grant must not block SDK-backed entities.
        /// The TRANSACTIONS handler calls it again and reports only that job as
        /// failed until Sage's remembered permission is granted.
        /// </summary>
        private static async Task<bool> EnsureComAuthorizationForTransactionsAsync(string companyName)
        {
            Helpers.SyncStatus.Instance.SetCheckingComAuthorization(
                "Checking Sage transaction access…");
            try
            {
                await ComCredentialProvisioner.EnsureProvisionedAsync(Config);
            }
            catch (Exception ex)
            {
                WriteToFile(DateTime.Now + ": Sage COM credential provisioning failed: " + ex.Message);
                Helpers.SyncStatus.Instance.SetComAuthorizationCheckFailed(
                    "Rutter could not prepare Sage transaction access: " + ex.Message);
                return false;
            }

            try
            {
                GeneralLedgerExporter.ProbeAccess(companyName, CompanyGuid);
                ComCredentialStore.MarkAuthorizationConfirmed(CompanyGuid, companyName);
                Helpers.SyncStatus.Instance.SetComAuthorizationGranted();
                WriteToFile(DateTime.Now + ": Sage COM transaction access granted.");
                return true;
            }
            catch (Exception ex)
            {
                WriteToFile(DateTime.Now + ": Sage COM transaction access check failed: " + ex.Message);
                Helpers.SyncStatus.Instance.SetNeedsComAuthorization(
                    "Open the configured company in Sage 50 and approve Rutter transaction access.");
                return false;
            }
        }

        private static async Task<ResponseObject> GetNextJobAsync(
            string accessKey, CancellationToken cancellationToken)
        {
            if (pendingReport != null)
                await PostReportAsync(pendingReport.Json, accessKey, pendingReport.OnAccepted);
            return TakeReportedJob() ?? await GetJobFromRutterAsync(accessKey, cancellationToken);
        }

        private static async Task<ResponseObject> GetJobFromRutterAsync(
            string AccessKey,
            CancellationToken cancellationToken)
        {
            using (HttpClient client = new HttpClient())
            {
                WriteToFile(
                    "Polling Rutter ingest for ConnectionId='"
                        + ConnectionId
                        + "'; AccessKeyLength="
                        + AccessKey.Length
                );
                var request = new HttpRequestMessage(HttpMethod.Post, Config.IngestUrl);
                request.Headers.Add(ConnectionProbe.IngestVersionHeaderName, ConnectionProbe.IngestVersion);
                request.Headers.Add(Sage50CapabilitiesHeader, Sage50Capabilities);
                request.Headers.TryAddWithoutValidation(
                    ConnectionProbe.ConnectorVersionHeaderName, AppVersion.Release);
                request.Headers.Add("Authorization", $"Bearer {AccessKey}");

                var requestBody = new
                {
                    connection = new
                    {
                        id = ConnectionId
                    }
                };

                request.Content = new StringContent(JsonConvert.SerializeObject(requestBody), Encoding.UTF8, "application/json");
                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(request, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (HttpRequestException ex)
                {
                    WriteToFile(DateTime.Now + ": Could not reach Rutter: " + ex.Message);
                    return null;
                }
                catch (TaskCanceledException ex)
                {
                    // HttpClient reports request timeouts as TaskCanceledException.
                    WriteToFile(DateTime.Now + ": Rutter poll timed out: " + ex.Message);
                    return null;
                }

                if (response.IsSuccessStatusCode)
                {
                    var responseContent = await response.Content.ReadAsStringAsync();
                    return JsonConvert.DeserializeObject<ResponseObject>(responseContent);
                }
                else
                {
                    var responseContent = await response.Content.ReadAsStringAsync();
                    WriteToFile(DateTime.Now + $": Failed to fetch job from Rutter. Status code: {response.StatusCode}, Response: {responseContent}");
                    return null;
                }
            }
        }

        private static async Task HandleInvoiceFetchJob(ResponseObject job, string accessKey, string companyName)
        {
            InvoiceWindowReader reader;
            var cursor = job.parameters?.cursor;
            if (!InvoiceFetchCache.TryGet(job.job_id, out reader))
            {
                if (!string.IsNullOrEmpty(cursor))
                {
                    await RequestListFetchRestartAsync(job, accessKey);
                    return;
                }
                reader = Sage50Repository.Instance.OpenInvoiceReader(companyName,
                    job.parameters?.updated_at, job.parameters?.updated_before,
                    job.parameters?.include_missing_timestamps ?? true,
                    job.parameters?.start_date, job.parameters?.end_date);
                InvoiceFetchCache.Put(job.job_id, reader);
            }
            if (!reader.MatchesCursor(cursor))
            {
                InvoiceFetchCache.Remove(job.job_id);
                await RequestListFetchRestartAsync(job, accessKey);
                return;
            }
            var page = reader.ReadPage(cursor, job.parameters?.limit ?? 50);
            int count = reader.AcceptedCount + page.Records.Count;
            SyncStatus.Instance.SetSyncing(job.platform_entity, count, 0);
            WriteToFile(DateTime.Now + ": Invoice window page size=" + page.Records.Count
                + " read=" + count + " final=" + (page.NextCursor == null)
                + " managedBytes=" + GC.GetTotalMemory(false)
                + " privateBytes=" + System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64);
            var report = JObject.FromObject(new
            {
                connection = new { id = ConnectionId }, job_id = job.job_id,
                type = job.type, platform_entity = job.platform_entity,
                parameters = job.parameters, data = page.Records
            }, JsonSerializer.Create(new JsonSerializerSettings
            {
                ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
            }));
            if (page.NextCursor != null) report["next_cursor"] = page.NextCursor;
            await PostReportAsync(report.ToString(Formatting.None), accessKey, () =>
            {
                reader.Accept(page);
                if (page.NextCursor == null)
                {
                    SyncStatus.Instance.SetEntitySynced(job.platform_entity, count);
                    InvoiceFetchCache.Remove(job.job_id);
                    NoteCycleJobSucceeded();
                }
            });
        }

        private static async Task HandleListFetchJob(ResponseObject job, string AccessKey, string CompanyName)
        {
            WriteToFile(DateTime.Now + ": Handling LIST_FETCH job for " + job.platform_entity);
            try
            {
                if (job.platform_entity == "INVOICES")
                {
                    await HandleInvoiceFetchJob(job, AccessKey, CompanyName);
                    return;
                }

                var jsonSettings = new JsonSerializerSettings
                {
                    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
                };

                // Load once per job into process memory; page from that list so
                // multi-page fetches are O(n) rather than O(n²/limit) Sage loads.
                List<object> allRecords;
                if (!JobFetchCache.TryGet(job.job_id, job.platform_entity, out allRecords))
                {
                    // A cursor means Rutter already accepted at least one page.
                    // If this process has no matching in-memory snapshot, it
                    // restarted mid-job. Never continue that old cursor against
                    // a newly loaded live Sage list: ask Rutter to reset this job
                    // to page one first.
                    if (!string.IsNullOrEmpty(job.parameters?.cursor))
                    {
                        await RequestListFetchRestartAsync(job, AccessKey);
                        return;
                    }

                    allRecords = GetEntityData(
                        job.platform_entity,
                        CompanyName,
                        job.parameters != null ? job.parameters.updated_at : null,
                        job.parameters != null ? job.parameters.start_date : null,
                        job.parameters != null ? job.parameters.end_date : null,
                        job.parameters != null ? job.parameters.updated_before : null,
                        job.parameters != null ? job.parameters.include_missing_timestamps : null);
                    allRecords = allRecords
                        .OrderBy(record => GetRecordId(record), StringComparer.Ordinal)
                        .ToList();
                    JobFetchCache.Put(job.job_id, job.platform_entity, allRecords);
                }

                int offset;
                var page = TakePage(allRecords, job.parameters, out string nextCursor, out offset);

                Helpers.SyncStatus.Instance.SetSyncing(
                    job.platform_entity,
                    offset + (page == null ? 0 : page.Count),
                    allRecords == null ? 0 : allRecords.Count);

                // Always report the full page. Unchanged-row dedupe is the
                // server upsert's job (content hash / platform_id match), not
                // the connector's. Delete monitoring is not supported: the Sage
                // Peachtree SDK has no deleted-entity query (no QBD
                // TxnDeleted/ListDeleted equivalent). Detecting hard deletes
                // would require full-inventory id set-diff across syncs; we
                // deliberately do not do that.
                WriteToFile(
                    DateTime.Now
                        + ": Fetched page offset=" + offset
                        + " size=" + (page == null ? 0 : page.Count)
                        + " of " + allRecords.Count + " "
                        + job.platform_entity + "(s)"
                        + (nextCursor == null ? " (final page)" : "; next_cursor=" + nextCursor));

                // next_cursor has to be absent, not null, on the final page.
                object responseObject;
                if (nextCursor == null)
                {
                    responseObject = new
                    {
                        connection = new { id = ConnectionId },
                        job_id = job.job_id,
                        type = job.type,
                        platform_entity = job.platform_entity,
                        parameters = job.parameters,
                        data = page,
                    };
                }
                else
                {
                    responseObject = new
                    {
                        connection = new { id = ConnectionId },
                        job_id = job.job_id,
                        type = job.type,
                        platform_entity = job.platform_entity,
                        parameters = job.parameters,
                        data = page,
                        next_cursor = nextCursor,
                    };
                }

                string jsonString = JsonConvert.SerializeObject(responseObject, jsonSettings);
                await PostReportAsync(jsonString, AccessKey, () =>
                {
                    if (nextCursor == null)
                    {
                        Helpers.SyncStatus.Instance.SetEntitySynced(job.platform_entity, allRecords.Count);
                        JobFetchCache.Remove(job.job_id, job.platform_entity);
                        NoteCycleJobSucceeded();
                    }
                });
            }
            catch (Exception ex) when (!(ex is ReportDeliveryException))
            {
                if (job.platform_entity == "INVOICES") InvoiceFetchCache.Remove(job.job_id);
                // "Authorization result = Pending" is not a crash, it is a person
                // needing to click something in Sage. Say so plainly.
                if (ex.Message.IndexOf("Pending", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Helpers.SyncStatus.Instance.SetNeedsAuthorization();
                }
                else
                {
                    Helpers.SyncStatus.Instance.SetError(ex.Message);
                }

                WriteToFile(DateTime.Now + ": Error handling LIST_FETCH job for " + job.platform_entity + ". Error: " + ex.Message);
                if (job.platform_entity == "INVOICES")
                    WriteToFile("Invoice read failure: " + ex + "; managedBytes=" + GC.GetTotalMemory(false));
                if (job.platform_entity == "TRANSACTIONS")
                    WriteToFile("General Ledger read failure: " + ex);
                // parameters must be echoed back even on the error path: Rutter
                // validates a LIST_FETCH report against a schema that requires it,
                // and rejects the report with a 500 when it is missing.
                var errorObject = new
                {
                    connection = new
                    {
                        id = ConnectionId
                    },
                    job_id = job.job_id,
                    type = job.type,
                    platform_entity = job.platform_entity,
                    parameters = job.parameters,
                    error_message = ex.Message
                };

                string jsonString = JsonConvert.SerializeObject(errorObject, new JsonSerializerSettings
                {
                    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
                });

                await PostToRutterAsync(jsonString, AccessKey);
                NoteCycleJobFailed();
            }
        }

        private static async Task RequestListFetchRestartAsync(
            ResponseObject job,
            string accessKey)
        {
            const string reason =
                "Connector restarted during a paged fetch; restart this job from page one.";
            WriteToFile(
                DateTime.Now
                    + ": Lost the in-memory snapshot for paged "
                    + job.platform_entity
                    + " job "
                    + job.job_id
                    + "; requesting a restart from page one.");
            Helpers.SyncStatus.Instance.SetIdle(
                "Connector restarted during "
                    + Helpers.SyncStatus.Friendly(job.platform_entity)
                    + ". Restarting that sync from the beginning…");

            // error_message makes this fail safely against an older backend
            // that does not understand restart_from_beginning. New backends
            // recognize the explicit flag before generic error handling.
            await PostToRutterAsync(Serialize(new
            {
                connection = new { id = ConnectionId },
                job_id = job.job_id,
                type = job.type,
                platform_entity = job.platform_entity,
                parameters = job.parameters,
                restart_from_beginning = true,
                error_message = reason,
            }), accessKey);
        }

        /// <summary>
        /// Cuts one page out of the records Sage gave us.
        ///
        /// Rutter sends a limit (and, after the first page, the id the last page
        /// ended on) and completes the job only when we answer without a
        /// next_cursor. The connector used to ignore both and post everything in a
        /// single body, which is survivable for a sample company and not for a real
        /// ledger.
        ///
        /// Paging is keyed on the record id rather than an offset: Sage is a live
        /// database, and an offset silently skips a record whenever something is
        /// inserted earlier in the order between pages.
        /// </summary>
        private static List<object> TakePage(
            List<object> records,
            Parameters parameters,
            out string nextCursor,
            out int offset)
        {
            nextCursor = null;
            offset = 0;
            if (records == null)
            {
                return new List<object>();
            }

            // Records are expected pre-sorted by id (HandleListFetchJob orders once).
            int startIndex = 0;
            if (!string.IsNullOrEmpty(parameters?.cursor))
            {
                startIndex = records.Count;
                for (int i = 0; i < records.Count; i++)
                {
                    if (StringComparer.Ordinal.Compare(GetRecordId(records[i]), parameters.cursor) > 0)
                    {
                        startIndex = i;
                        break;
                    }
                }
            }

            offset = startIndex;
            int remaining = records.Count - startIndex;
            if (remaining <= 0)
            {
                return new List<object>();
            }

            int limit = parameters != null && parameters.limit > 0 ? parameters.limit : remaining;
            var page = records.Skip(startIndex).Take(Math.Min(limit, remaining)).ToList();
            if (remaining > limit)
            {
                nextCursor = GetRecordId(page[page.Count - 1]);
            }
            return page;
        }

        /// <summary>
        /// Every record we send Rutter carries an ID property (AccountBody,
        /// ChartofVendor, ChartofCustomer). Reflection keeps the paging code from
        /// having to know which one it is holding.
        /// </summary>
        private static string GetRecordId(object record)
        {
            var property = record?.GetType().GetProperty("ID");
            return property?.GetValue(record)?.ToString() ?? string.Empty;
        }

        private static List<object> GetEntityData(
            string entity,
            string companyName,
            string updatedAt,
            string startDate = null,
            string endDate = null,
            string updatedBefore = null,
            bool? includeMissingTimestamps = null)
        {
            // Default true preserves side-refresh over-fetch for untimestamped rows.
            bool includeMissing = includeMissingTimestamps ?? true;
            WriteToFile(DateTime.Now + $": Fetching {entity} data for company: {companyName} with updated_at: {updatedAt}"
                + (updatedBefore != null ? $", updated_before: {updatedBefore}" : "")
                + $", include_missing_timestamps: {includeMissing}"
                + (startDate != null || endDate != null
                    ? $", date window [{startDate ?? ".."}..{endDate ?? ".."}]"
                    : ""));
            List<object> data = new List<object>();

            switch (entity)
            {
                case "VENDORS":
                    var vendors = Sage50Repository.Instance.GetVendors(companyName, updatedAt, updatedBefore, includeMissing);
                    WriteToFile(DateTime.Now + $": Retrieved {vendors.Count} vendors from Sage 50 before filtering.");
                    data = vendors.Cast<object>().ToList();
                    break;
                case "ACCOUNTS":
                    var accounts = Sage50Repository.Instance.GetAccounts(companyName).Select(account => new AccountBody
                    {
                        ID = account.ID,
                        Description = account.Description,
                        Classification = account.Classification,
                        IsInactive = account.IsInactive,
                        Key = account.Key
                    }).Cast<object>().ToList();
                    WriteToFile(DateTime.Now + $": Retrieved {accounts.Count} accounts from Sage 50.");
                    data = accounts;
                    break;
                case "CUSTOMERS":
                    var customers = Sage50Repository.Instance.GetCustomers(companyName, updatedAt, updatedBefore, includeMissing);
                    WriteToFile(DateTime.Now + $": Retrieved {customers.Count} customers from Sage 50.");
                    data = customers.Cast<object>().ToList();
                    break;
                case "COMPANY_INFO":
                    // One record, no timestamp to filter on, so updated_at is not
                    // consulted: this always answers with the company as it is now
                    // and Rutter dedupes on $.id.
                    var companyInfo = Sage50Repository.Instance.GetCompanyInfo(companyName);
                    data = companyInfo == null
                        ? new List<object>()
                        : new List<object> { companyInfo };
                    break;
                case "JOURNAL_ENTRIES":
                    var journalEntries = Sage50Repository.Instance.GetJournalEntries(companyName, updatedAt, updatedBefore, includeMissing);
                    WriteToFile(DateTime.Now + $": Retrieved {journalEntries.Count} journal entries from Sage 50.");
                    data = journalEntries.Cast<object>().ToList();
                    break;
                case "INVOICES":
                    var invoices = Sage50Repository.Instance.GetInvoices(companyName, updatedAt, updatedBefore, includeMissing);
                    WriteToFile(DateTime.Now + $": Retrieved {invoices.Count} invoices from Sage 50.");
                    data = invoices.Cast<object>().ToList();
                    break;
                case "BILLS":
                    var bills = Sage50Repository.Instance.GetBills(companyName, updatedAt, updatedBefore, includeMissing);
                    WriteToFile(DateTime.Now + $": Retrieved {bills.Count} bills from Sage 50.");
                    data = bills.Cast<object>().ToList();
                    break;
                case "INVOICE_CREDIT_MEMOS":
                    data = Sage50Repository.Instance.GetCustomerCreditMemos(companyName, updatedAt, updatedBefore, includeMissing)
                        .Cast<object>().ToList();
                    break;
                case "VENDOR_CREDITS":
                    data = Sage50Repository.Instance.GetVendorCreditMemos(companyName, updatedAt, updatedBefore, includeMissing)
                        .Cast<object>().ToList();
                    break;
                case "CUSTOMER_REFUNDS":
                    data = Sage50Repository.Instance.GetCustomerRefunds(companyName, updatedAt, updatedBefore, includeMissing)
                        .Cast<object>().ToList();
                    break;
                case "EXPENSE_REFUNDS":
                    data = Sage50Repository.Instance.GetVendorRefunds(companyName, updatedAt, updatedBefore, includeMissing)
                        .Cast<object>().ToList();
                    break;
                case "EXPENSES":
                    var expenses = Sage50Repository.Instance.GetExpenses(companyName, updatedAt, updatedBefore, includeMissing);
                    WriteToFile(DateTime.Now + $": Retrieved {expenses.Count} payments from Sage 50.");
                    data = expenses.Cast<object>().ToList();
                    break;
                case "ITEMS":
                    var items = Sage50Repository.Instance.GetItems(companyName);
                    WriteToFile(DateTime.Now + $": Retrieved {items.Count} inventory items from Sage 50.");
                    data = items.Cast<object>().ToList();
                    break;
                case "INVOICE_PAYMENTS":
                    var invoicePayments = Sage50Repository.Instance.GetInvoicePayments(companyName, updatedAt, updatedBefore, includeMissing);
                    WriteToFile(DateTime.Now + $": Retrieved {invoicePayments.Count} receipts from Sage 50.");
                    data = invoicePayments.Cast<object>().ToList();
                    break;
                case "EMPLOYEES":
                    var employees = Sage50Repository.Instance.GetEmployees(companyName, updatedAt);
                    WriteToFile(DateTime.Now + $": Retrieved {employees.Count} employees from Sage 50.");
                    data = employees.Cast<object>().ToList();
                    break;
                case "TRANSACTIONS":
                    var transactions = Sage50Repository.Instance.GetTransactions(companyName, startDate, endDate);
                    WriteToFile(DateTime.Now + $": Retrieved {transactions.Count} GL transactions from Sage 50 COM exporter.");
                    data = transactions.Cast<object>().ToList();
                    break;
                default:
                    throw new ArgumentException("Unknown platform entity: " + entity);
            }

            // TRANSACTIONS are already filtered by the COM exporter with a
            // validated half-open date window (start <= date < end). The
            // generic FilterByDateWindow uses string comparison and
            // inclusive-inclusive semantics, which would both double-filter
            // and disagree with the exporter on the end boundary. The
            // backend also sends ISO timestamps as start_date / end_date,
            // so string comparison against yyyy-MM-dd GL dates would be
            // incorrect.
            if (entity != "TRANSACTIONS")
            {
                data = FilterByDateWindow(data, startDate, endDate);
            }
            WriteToFile(DateTime.Now + $": Returning {data.Count} {entity}(s) after filtering.");
            return data;
        }

        /// <summary>
        /// Fiscal / date window on transaction bodies that expose a Date property
        /// (yyyy-MM-dd). Non-transaction entities are unaffected.
        /// </summary>
        private static List<object> FilterByDateWindow(List<object> records, string startDate, string endDate)
        {
            if (records == null || records.Count == 0) return records ?? new List<object>();
            if (string.IsNullOrEmpty(startDate) && string.IsNullOrEmpty(endDate)) return records;

            return records.Where(record =>
            {
                var prop = record?.GetType().GetProperty("Date");
                if (prop == null) return true;
                string date = prop.GetValue(record) as string;
                if (string.IsNullOrEmpty(date)) return true;
                if (!string.IsNullOrEmpty(startDate) && string.CompareOrdinal(date, startDate) < 0) return false;
                if (!string.IsNullOrEmpty(endDate) && string.CompareOrdinal(date, endDate) > 0) return false;
                return true;
            }).ToList();
        }

        /// <summary>
        /// Tells Rutter we cannot service a job, so it reaches a terminal state
        /// instead of being re-served on every poll.
        /// </summary>
        private static async Task ReportUnsupportedJob(ResponseObject job, string AccessKey, string reason)
        {
            WriteToFile(DateTime.Now + ": " + reason);
            Helpers.SyncStatus.Instance.SetError(reason);

            var errorObject = new
            {
                connection = new { id = ConnectionId },
                job_id = job.job_id,
                type = job.type,
                platform_entity = job.platform_entity,
                parameters = job.parameters,
                error_message = reason,
            };

            await PostToRutterAsync(Serialize(errorObject), AccessKey);
            NoteCycleJobFailed();
        }

        /// <summary>
        /// Reads one record back from Sage by its id. Rutter uses this to confirm
        /// what a write actually produced, rather than trusting what it sent.
        /// </summary>
        private static async Task HandleIdFetchJob(ResponseObject job, string AccessKey, string companyName)
        {
            WriteToFile(DateTime.Now + ": Handling ID_FETCH job for " + job.platform_entity);
            try
            {
                if (job.platform_entity != "VENDORS")
                {
                    await ReportUnsupportedJob(job, AccessKey,
                        "ID_FETCH is not supported for " + job.platform_entity + ".");
                    return;
                }

                string platformId = job.parameters?.platform_id;
                if (string.IsNullOrEmpty(platformId))
                {
                    await ReportUnsupportedJob(job, AccessKey, "ID_FETCH job did not include a platform_id.");
                    return;
                }

                Helpers.SyncStatus.Instance.SetSyncing(job.platform_entity, 0, 1);
                var vendor = Sage50Repository.Instance.GetVendorById(companyName, platformId);
                var data = vendor == null ? new List<VendorBody>() : new List<VendorBody> { vendor };
                WriteToFile(DateTime.Now + ": ID_FETCH found " + data.Count + " vendor(s) for id '" + platformId + "'");

                await PostToRutterAsync(Serialize(new
                {
                    connection = new { id = ConnectionId },
                    job_id = job.job_id,
                    type = job.type,
                    platform_entity = job.platform_entity,
                    parameters = job.parameters,
                    data = data,
                }), AccessKey);

                Helpers.SyncStatus.Instance.SetEntitySynced(job.platform_entity, data.Count);
                NoteCycleJobSucceeded();
            }
            catch (Exception ex) when (!(ex is ReportDeliveryException))
            {
                await ReportJobError(job, AccessKey, ex);
            }
        }

        /// <summary>
        /// Applies an update in Sage, then reports the record as Sage holds it
        /// afterwards.
        /// </summary>
        private static async Task HandleUpdateVendorJob(ResponseObject job, string AccessKey, string companyName)
        {
            WriteToFile(DateTime.Now + ": Handling UPDATE job for " + job.platform_entity);
            try
            {
                if (job.platform_entity != "VENDORS")
                {
                    await ReportUnsupportedJob(job, AccessKey,
                        "UPDATE is not supported for " + job.platform_entity + ".");
                    return;
                }

                string platformId = job.parameters?.platform_id;
                if (string.IsNullOrEmpty(platformId))
                {
                    await ReportUnsupportedJob(job, AccessKey, "UPDATE job did not include a platform_id.");
                    return;
                }
                if (job.update_body == null)
                {
                    await ReportUnsupportedJob(job, AccessKey, "UPDATE job did not include an update_body.");
                    return;
                }

                Helpers.SyncStatus.Instance.SetSyncing(job.platform_entity, 0, 1);
                var changes = JsonConvert.DeserializeObject<VendorBody>(job.update_body.ToString());
                var updated = Sage50Repository.Instance.UpdateVendor(companyName, platformId, changes);
                WriteToFile(DateTime.Now + ": Updated vendor '" + platformId + "' in Sage 50");

                await PostToRutterAsync(Serialize(new
                {
                    connection = new { id = ConnectionId },
                    job_id = job.job_id,
                    type = job.type,
                    platform_entity = job.platform_entity,
                    parameters = job.parameters,
                    data = new List<VendorBody> { updated },
                }), AccessKey);

                Helpers.SyncStatus.Instance.SetEntitySynced(job.platform_entity, 1);
                NoteCycleJobSucceeded();
            }
            catch (Exception ex) when (!(ex is ReportDeliveryException))
            {
                await ReportJobError(job, AccessKey, ex);
            }
        }

        private static async Task HandleDeleteVendorJob(ResponseObject job, string AccessKey, string companyName)
        {
            WriteToFile(DateTime.Now + ": Handling DELETE job for " + job.platform_entity);
            try
            {
                if (job.platform_entity != "VENDORS")
                {
                    await ReportUnsupportedJob(job, AccessKey,
                        "DELETE is not supported for " + job.platform_entity + ".");
                    return;
                }

                string platformId = job.parameters?.platform_id;
                if (string.IsNullOrEmpty(platformId))
                {
                    await ReportUnsupportedJob(job, AccessKey, "DELETE job did not include a platform_id.");
                    return;
                }

                Helpers.SyncStatus.Instance.SetSyncing(job.platform_entity, 0, 1);
                bool deleted = Sage50Repository.Instance.DeleteVendor(companyName, platformId);
                WriteToFile(DateTime.Now + ": DELETE vendor '" + platformId + "' - "
                    + (deleted ? "removed" : "no such vendor, treating as already deleted"));

                await PostToRutterAsync(Serialize(new
                {
                    connection = new { id = ConnectionId },
                    job_id = job.job_id,
                    type = job.type,
                    platform_entity = job.platform_entity,
                    parameters = job.parameters,
                    platform_id = platformId,
                }), AccessKey);
                NoteCycleJobSucceeded();
            }
            catch (Exception ex) when (!(ex is ReportDeliveryException))
            {
                await ReportJobError(job, AccessKey, ex);
            }
        }

        /// <summary>
        /// Reports a job failure, distinguishing "Sage has not authorized us" from
        /// a genuine error so the UI can say something useful.
        /// </summary>
        private static async Task ReportJobError(ResponseObject job, string AccessKey, Exception ex)
        {
            if (ex.Message.IndexOf("Pending", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Helpers.SyncStatus.Instance.SetNeedsAuthorization();
            }
            else
            {
                Helpers.SyncStatus.Instance.SetError(ex.Message);
            }

            WriteToFile(DateTime.Now + ": Error handling " + job.type + " job for " + job.platform_entity + ". Error: " + ex.Message);

            await PostToRutterAsync(Serialize(new
            {
                connection = new { id = ConnectionId },
                job_id = job.job_id,
                type = job.type,
                platform_entity = job.platform_entity,
                parameters = job.parameters,
                error_message = ex.Message,
            }), AccessKey);
            NoteCycleJobFailed();
        }

        /// <summary>
        /// Serialize a payload for Rutter. Always the anonymous object directly —
        /// see the note in HandleListFetchJob about JObject.FromObject silently
        /// discarding the camelCase resolver.
        /// </summary>
        private static string Serialize(object payload)
        {
            return JsonConvert.SerializeObject(payload, new JsonSerializerSettings
            {
                ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
            });
        }

        private static async Task HandleCreateVendorJob(ResponseObject job, string AccessKey, string companyName)
        {
            WriteToFile(DateTime.Now + ": Handling CREATE job for VENDORS");
            try
            {
                var vendorBody = JsonConvert.DeserializeObject<VendorBody>(job.create_body.data.ToString());
                WriteToFile(DateTime.Now + ": Creating Vendor in Sage 50: " + vendorBody.Name);

                // Create the vendor in Sage 50
                var createdVendor = Sage50Repository.Instance.CreateVendor(companyName, vendorBody);
                if (createdVendor != null)
                {
                    // Fetch the created vendor to ensure complete details
                    var fetchedVendor = Sage50Repository.Instance.GetVendorById(companyName, createdVendor.ID);
                    if (fetchedVendor != null)
                    {
                        WriteToFile(DateTime.Now + ": Created Vendor in Sage 50: " + fetchedVendor.Name);

                        var responseObject = new
                        {
                            connection = new
                            {
                                id = ConnectionId
                            },
                            job_id = job.job_id,
                            type = job.type,
                            platform_entity = job.platform_entity,
                            data = new List<VendorBody> { fetchedVendor }
                        };

                        string jsonString = JsonConvert.SerializeObject(responseObject, new JsonSerializerSettings
                        {
                            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
                        });

                        await PostToRutterAsync(jsonString, AccessKey);
                        NoteCycleJobSucceeded();
                    }
                    else
                    {
                        WriteToFile(DateTime.Now + ": Failed to fetch the created vendor from Sage 50.");
                    }
                }
                else
                {
                    WriteToFile(DateTime.Now + ": Failed to create vendor in Sage 50.");
                }
            }
            catch (Exception ex) when (!(ex is ReportDeliveryException))
            {
                WriteToFile(DateTime.Now + ": Error handling CREATE job for VENDORS. Error: " + ex.Message);
                var errorObject = new
                {
                    connection = new
                    {
                        id = ConnectionId
                    },
                    job_id = job.job_id,
                    type = job.type,
                    platform_entity = job.platform_entity,
                    error_message = ex.Message
                };

                string jsonString = JsonConvert.SerializeObject(errorObject, new JsonSerializerSettings
                {
                    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
                });

                await PostToRutterAsync(jsonString, AccessKey);
                NoteCycleJobFailed();
            }
        }



        // A report can carry the result of a Sage load that took hours (4,869
        // bills took 46 hours on a real customer file, 2026-10-04), and on that
        // file one DNS blip on the first page's upload crashed the worker before
        // anything reached Rutter. Ride out a short network outage before giving
        // up. Reports are
        // safe to resend: the server upserts each page and the cursor it saves is
        // the same on every attempt.
        private const int ReportAttempts = 8;

        private sealed class ReportDeliveryException : Exception
        {
            public ReportDeliveryException(string message, Exception inner = null) : base(message, inner) { }
        }

        private sealed class PendingReport
        {
            public string Json;
            public Action OnAccepted;
        }

        // Worker-owned, process-local state. Company switches clear both along
        // with the Sage snapshot; worker restarts retain them.
        private static PendingReport pendingReport;
        private static ResponseObject nextReportedJob;

        private static ResponseObject TakeReportedJob()
        {
            return Interlocked.Exchange(ref nextReportedJob, null);
        }

        private static Task PostToRutterAsync(string jsonString, string AccessKey)
        {
            return PostReportAsync(jsonString, AccessKey, null);
        }

        private static async Task PostReportAsync(string jsonString, string accessKey, Action onAccepted)
        {
            pendingReport = new PendingReport { Json = jsonString, OnAccepted = onAccepted };
            for (int attempt = 1; attempt <= ReportAttempts; attempt++)
            {
                try
                {
                    if (await TryPostToRutterAsync(jsonString, accessKey))
                    {
                        pendingReport = null;
                        onAccepted?.Invoke();
                        return;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
                {
                    WriteToFile(DateTime.Now + ": Could not reach Rutter to post a report: " + ex.Message);
                    if (attempt == ReportAttempts)
                        throw new ReportDeliveryException("Report upload exhausted its retries.", ex);
                }

                if (attempt == ReportAttempts)
                    throw new ReportDeliveryException("Report upload exhausted its retries without acknowledgment.");

                TimeSpan delay = CalculateRetryDelay(attempt);
                WriteToFile(DateTime.Now + ": Retrying report post (attempt " + (attempt + 1)
                    + " of " + ReportAttempts + ") in " + Math.Ceiling(delay.TotalSeconds) + "s.");
                await Task.Delay(delay);
            }
        }

        /// <summary>Only a successful HTTP response acknowledges a report.</summary>
        private static async Task<bool> TryPostToRutterAsync(string jsonString, string AccessKey)
        {
            using (HttpClient client = new HttpClient())
            using (var request = new HttpRequestMessage(HttpMethod.Post, Config.IngestUrl))
            {
                request.Headers.Add(ConnectionProbe.IngestVersionHeaderName, ConnectionProbe.IngestVersion);
                request.Headers.Add(Sage50CapabilitiesHeader, Sage50Capabilities);
                request.Headers.TryAddWithoutValidation(
                    ConnectionProbe.ConnectorVersionHeaderName, AppVersion.Release);
                request.Headers.Add("Authorization", $"Bearer {AccessKey}");
                request.Content = new StringContent(jsonString, Encoding.UTF8, "application/json");

                using (var response = await client.SendAsync(request))
                {
                    var responseContent = await response.Content.ReadAsStringAsync();
                    if (!response.IsSuccessStatusCode)
                    {
                        int status = (int)response.StatusCode;
                        WriteToFile(DateTime.Now + $": Failed to post to Rutter. Status code: {status} {response.StatusCode}");
                        if (status == 502 || status == 503 || status == 504)
                            return false;
                        throw new ReportDeliveryException("Rutter rejected report with HTTP " + status + ".");
                    }

                    // Reports and polls have the same response contract. The
                    // server already claimed this job: service it before polling
                    // again, otherwise another enqueued job can hide it.
                    try
                    {
                        var nextJob = JsonConvert.DeserializeObject<ResponseObject>(responseContent);
                        if (!string.IsNullOrEmpty(nextJob?.type))
                            nextReportedJob = nextJob;
                    }
                    catch (JsonException ex)
                    {
                        // The report was acknowledged. Do not resend an accepted
                        // write because a proxy supplied a malformed response body.
                        WriteToFile(DateTime.Now + ": Accepted report had an invalid job response; polling again: " + ex.Message);
                    }
                    WriteToFile(DateTime.Now + $": Successfully posted to Rutter. Status code: {(int)response.StatusCode} {response.StatusCode}");
                    return true;
                }
            }
        }

        private static void NoteCycleJobSucceeded()
        {
            cycleSucceeded++;
        }

        private static void NoteCycleJobFailed()
        {
            cycleFailed++;
        }

        /// <summary>
        /// NOOP means this pass is over: Rutter has no further job for the
        /// connection. Stamp the completion time when at least one job in the
        /// pass was acknowledged. A pass that only failed (or an idle poll that
        /// found nothing queued) leaves the previous time in place.
        ///
        /// Individual job failures do not block the stamp. The hourly refresh
        /// still re-reads the company, and a denied COM grant fails only
        /// TRANSACTIONS while the other entities succeed. The log line carries
        /// the failure count. Per-entity times stay on the list in the window.
        /// </summary>
        private static void CompleteSyncCycle()
        {
            int succeeded = cycleSucceeded;
            int failed = cycleFailed;
            cycleSucceeded = 0;
            cycleFailed = 0;
            if (succeeded == 0)
            {
                if (failed > 0)
                {
                    WriteToFile(
                        DateTime.Now
                            + ": Sync cycle finished with "
                            + failed
                            + " failed job(s) and no successful job; last sync completed time was not updated.");
                }
                return;
            }

            DateTime completed = DateTime.Now;
            Helpers.SyncStatus.Instance.RecordCycleCompleted(completed);
            try
            {
                SyncCompletionStore.Save(ConnectionId, CompanyGuid, CompanyName, completed);
            }
            catch (Exception ex)
            {
                WriteToFile(
                    DateTime.Now + ": Could not save last sync completed time: " + ex.Message);
            }

            WriteToFile(
                DateTime.Now
                    + ": Sync cycle completed: "
                    + SyncStatus.FormatCompleted(completed)
                    + " ("
                    + succeeded
                    + " job(s) succeeded"
                    + (failed == 0 ? "" : ", " + failed + " failed")
                    + ").");
        }

        private static string DescribeStartupVersion()
        {
            string os = Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit";
            string process = Environment.Is64BitProcess ? "64-bit" : "32-bit";
            return "Rutter Sage 50 Connector version "
                + AppVersion.Release
                + " (assembly "
                + AppVersion.AssemblyVersionText
                + "); Sage SDK "
                + SageSdkVersionText()
                + "; OS "
                + os
                + "; process "
                + process;
        }

        private static string SageSdkVersionText()
        {
            try
            {
                Assembly sdk = typeof(AuthorizationResult).Assembly;
                string location = sdk.Location;
                if (!string.IsNullOrEmpty(location))
                {
                    System.Diagnostics.FileVersionInfo info =
                        System.Diagnostics.FileVersionInfo.GetVersionInfo(location);
                    if (!string.IsNullOrWhiteSpace(info.FileVersion))
                        return info.FileVersion;
                }
                Version version = sdk.GetName().Version;
                return version == null ? "unknown" : version.ToString();
            }
            catch
            {
                return "unknown";
            }
        }

        private static readonly object logLock = new object();
        private static volatile bool logSessionHeaderWritten;

        public static void WriteToFile(string message)
        {
            string logMessage = DateTime.Now.ToString() + ": " + message;

            // Build the header outside the lock. Loading the Sage assembly from
            // inside the lock could deadlock if that load logged anything.
            // There is no log rotation; this header is the first line of the
            // process, including a run that fails before the startup block.
            string header = null;
            if (!logSessionHeaderWritten)
                header = DateTime.Now.ToString() + ": " + DescribeStartupVersion();

            lock (logLock)
            {
                bool writeHeader = header != null && !logSessionHeaderWritten;
                if (writeHeader) logSessionHeaderWritten = true;

                using (StreamWriter writer = new StreamWriter(ConnectorConfig.ResolveLogFilePath(), true))
                {
                    if (writeHeader) writer.WriteLine(header);
                    writer.WriteLine(logMessage);
                    writer.Close();
                }

                // A missing console must not drop the log line. WinExe runs
                // usually have nowhere for stdout to go.
                try
                {
                    if (writeHeader) Console.WriteLine(header);
                    Console.WriteLine(logMessage);
                }
                catch
                {
                    // The file write above is the record that matters.
                }
            }
        }
    }
}
