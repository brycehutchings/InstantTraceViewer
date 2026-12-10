using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Hexa.NET.ImGui;
using InstantTraceViewer;
using InstantTraceViewer.Adb;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace InstantTraceViewerUI
{
    internal class MainWindow : IDisposable, IUiCommands
    {
        private static readonly bool s_isPackaged = GetIsPackaged();

        private static bool GetIsPackaged()
        {
            uint length = 0;
            return (WIN32_ERROR)PInvoke.GetCurrentPackageFullName(ref length, null) != WIN32_ERROR.APPMODEL_ERROR_NO_PACKAGE;
        }

        private readonly AdbClient _adbClient = new AdbClient();
        private const string PerfettoConfigFileFilter = "*.pbtx;*.pbtxt;*.txtpb;*.textproto";
        private CancellationTokenSource _adbDevicesTokenSource = new CancellationTokenSource();
        private Task _adbDevicesTask = null;
        private IReadOnlyList<AdbDevice> _adbDevices = null;
        private Exception _adbDevicesException = null;

        record class MessageBoxData(string Message, string Title, bool IsError);
        private bool _messageBoxDoPopup = false;
        private MessageBoxData? _messageBox = null;

        private Etw.OpenActiveSession _openActiveSession = new();
        private Symbols.SymbolPathsWindow _symbolPathsWindow = new();
        private List<IWindow> _windows = new();
        private List<IWindow> _pendingWindows = new();
        private bool _showOpenActiveSession;
        private bool _showSymbolPathsWindow;
        private bool _isDisposed;

        public MainWindow(string[] args)
        {
            if (args.Length == 1)
            {
                OpenFile(args[0]);
            }
        }

        private void OpenFile(string file)
        {
            try
            {
                if (Etw.EtwTraceSource.EtlFileExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                {
                    var etlSession = Etw.EtwTraceSource.CreateEtlSession(file);
                    _windows.Add(new LogViewerWindow(etlSession));
                }
                else if (string.Equals(Path.GetExtension(file), ".wprp", StringComparison.OrdinalIgnoreCase))
                {
                    var wprp = Etw.Wprp.Load(file);
                    var realTimeSession = Etw.EtwTraceSource.CreateRealTimeSession(wprp.Profiles[0].ConvertToSessionProfile());
                    _windows.Add(new LogViewerWindow(realTimeSession));
                }
                else if (string.Equals(Path.GetExtension(file), ".csv", StringComparison.OrdinalIgnoreCase))
                {
                    // TODO: We need a --no-header option for CSV files.
                    var csvTableSource = new CsvTableSource(file, firstRowIsHeader: true, readInBackground: true);
                    _windows.Add(new LogViewerWindow(csvTableSource));
                }
                else if (string.Equals(Path.GetExtension(file), ".tsv", StringComparison.OrdinalIgnoreCase))
                {
                    // TODO: We need a --no-header option for TSV files.
                    var tsvTableSource = new TsvTableSource(file, firstRowIsHeader: true, readInBackground: true);
                    _windows.Add(new LogViewerWindow(tsvTableSource));
                }
                else if (Perfetto.PerfettoTraceSource.IsPerfettoFile(file))
                {
                    var perfettoTableSource = new Perfetto.PerfettoTraceSource(file);
                    _windows.Add(new LogViewerWindow(perfettoTableSource));
                }
                else if (AdbLogcatTextParser.IsLogcatFile(file))
                {
                    var logcatFileTraceSource = new Logcat.LogcatFileTraceSource(file);
                    _windows.Add(new LogViewerWindow(logcatFileTraceSource));
                }
                else
                {
                    throw new InvalidOperationException($"Unknown file type.");
                }
            }
            catch (Exception ex)
            {
                ShowMessageBox($"Failed to open file {file}\n\n{ex.Message}", "Error", isError: true);
            }
        }

        public bool IsExitRequested { get; private set; }

        public void AddWindow(IWindow window)
        {
            // Can't add to _windows since the collection might be enumerated during the add.
            _pendingWindows.Add(window);
        }

        public void ShowMessageBox(string message, string title, bool isError)
        {
            _messageBox = new MessageBoxData(message, title, isError);
            _messageBoxDoPopup = true;
        }

        public void ShowSymbolPathsWindow()
        {
            _showSymbolPathsWindow = true;
            ImGui.SetWindowFocus(Symbols.SymbolPathsWindow.WindowName);
        }

        public void Draw()
        {
            // Handle drag-and-drop requests.
            foreach (string file in Win32ImGuiHost.TakeDroppedFiles())
            {
                OpenFile(file);
            }

            uint dockId = ImGui.DockSpaceOverViewport();

            DrawMenuBar();

            // Force the (first) next window to be docked to fill window. Generally this is what people will want, rather than a smaller, floating window.
            ImGui.SetNextWindowDockID(dockId, ImGuiCond.FirstUseEver);

            _windows.AddRange(_pendingWindows);
            _pendingWindows.Clear();

            for (int i = 0; i < _windows.Count; i++)
            {
                if (!_windows[i].DrawWindow(this))
                {
                    _windows[i].Dispose();
                    _windows.RemoveAt(i);
                    i--;
                }
            }

            if (_showOpenActiveSession)
            {
                _openActiveSession.DrawWindow(this, ref _showOpenActiveSession);
            }

            if (_showSymbolPathsWindow)
            {
                _symbolPathsWindow.DrawWindow(ref _showSymbolPathsWindow);
            }

            DrawMessageBox();
        }

        private void DrawMessageBox()
        {
            if (_messageBoxDoPopup)
            {
                Debug.Assert(_messageBox != null);
                ImGui.OpenPopup("###GlobalModalMessage");
                _messageBoxDoPopup = false;
            }

            if (_messageBox != null && ImGui.BeginPopupModal($"{_messageBox.Title}###GlobalModalMessage", ImGuiWindowFlags.AlwaysAutoResize))
            {
                ImGui.TextUnformatted(_messageBox.Message);
                ImGui.NewLine();

                // "OK" results in an awkardly small button, so make it wider by increasing padding.
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(32, ImGui.GetStyle().FramePadding.Y));
                if (ImGui.Button("OK"))
                {
                    ImGui.CloseCurrentPopup();
                    _messageBox = null;
                }
                ImGui.PopStyleVar();
                ImGui.EndPopup();
            }
        }

        private void DrawMenuBar()
        {
            if (ImGui.BeginMainMenuBar())
            {
                ImGui.SetNextItemShortcut((int)(ImGuiKey.F | ImGuiKey.ModAlt), ImGuiInputFlags.RouteGlobal);
                if (ImGui.BeginMenu("File"))
                {
                    if (ImGui.BeginMenu("Settings"))
                    {
                        // AppxManifest for MSIX will handle associating the app with all supported file extensions.
                        if (!s_isPackaged)
                        {
                            if (ImGui.MenuItem("Associate with .etl extension"))
                            {
                                Settings.AssociateWithEtlExtensions();
                            }
                        }

                        ImGuiTheme theme = Settings.Theme;
                        if (ImGui.BeginMenu("Theme"))
                        {
                            if (ImGui.MenuItem("Light", "", theme == ImGuiTheme.Light))
                            {
                                Settings.Theme = ImGuiTheme.Light;
                            }
                            else if (ImGui.MenuItem("Dark", "", theme == ImGuiTheme.Dark))
                            {
                                Settings.Theme = ImGuiTheme.Dark;
                            }
                            ImGui.EndMenu();
                        }

                        FontType font = Settings.Font;
                        if (ImGui.BeginMenu("Font"))
                        {
                            if (ImGui.MenuItem("Segoe UI", "", font == FontType.SegoeUI))
                            {
                                Settings.Font = FontType.SegoeUI;
                            }
                            else if (ImGui.MenuItem("Droid Sans", "", font == FontType.DroidSans))
                            {
                                Settings.Font = FontType.DroidSans;
                            }
                            else if (ImGui.MenuItem("Cascadia Mono (fixed)", "", font == FontType.CascadiaMono))
                            {
                                Settings.Font = FontType.CascadiaMono;
                            }
                            else if (ImGui.MenuItem("Proggy Clean (13px fixed)", "", font == FontType.ProggyClean))
                            {
                                Settings.Font = FontType.ProggyClean;
                            }
                            ImGui.EndMenu();
                        }

                        ImGui.BeginDisabled(Settings.Font == FontType.ProggyClean);
                        if (ImGui.BeginMenu("Font size"))
                        {
                            foreach (int fontSize in new[] { 12, 13, 14, 15, 16, 17, 18, 20, 22, 24 })
                            {
                                if (ImGui.MenuItem(fontSize.ToString(), "", Settings.FontSize == fontSize))
                                {
                                    Settings.FontSize = fontSize;
                                }
                            }
                            ImGui.EndMenu();
                        }
                        ImGui.EndDisabled();

                        if (ImGui.MenuItem("Symbol paths..."))
                        {
                            ShowSymbolPathsWindow();
                        }

                        ImGui.EndMenu();
                    }

                    ImGui.Separator();

                    if (ImGui.MenuItem("Exit", "ALT+F4"))
                    {
                        IsExitRequested = true;
                    }

                    ImGui.EndMenu();
                }

                ImGui.SetNextItemShortcut((int)(ImGuiKey.E | ImGuiKey.ModAlt), ImGuiInputFlags.RouteGlobal);
                if (ImGui.BeginMenu("Etw"))
                {
                    if (ImGui.MenuItem("Open ETL file..."))
                    {
                        string joinedExts = string.Join(';', Etw.EtwTraceSource.EtlFileExtensions.Select(ext => $"*{ext}"));

                        // TODO: This blocks the render thread
                        string file = FileDialog.OpenFile($"ETL Trace Files ({joinedExts})|{joinedExts}",
                            Settings.EtlOpenLocation);
                        if (!string.IsNullOrEmpty(file))
                        {
                            Settings.EtlOpenLocation = Path.GetDirectoryName(file);
                            try
                            {
                                var etlSession = Etw.EtwTraceSource.CreateEtlSession(file);
                                if (etlSession.LostEvents > 0)
                                {
                                    ShowMessageBox($"{Path.GetFileName(file)} has {etlSession.LostEvents:N0} lost events.", "Warning", isError: false);
                                }

                                _windows.Add(new LogViewerWindow(etlSession));
                            }
                            catch (Exception ex)
                            {
                                ShowMessageBox($"Failed to open .etl file.\n\n{ex.Message}", "Error", isError: true);
                            }
                        }
                    }

                    if (ImGui.MenuItem("Open active session..."))
                    {
                        _showOpenActiveSession = true;
                    }

                    ImGui.SeparatorText("Real-time");

                    if (ImGui.MenuItem("Start custom session..."))
                    {
                        _windows.Add(new Etw.StartRealTimeSessionWindow());
                    }

                    if (ImGui.MenuItem("Start from WPRP file..."))
                    {
                        // TODO: This blocks the render thread
                        string file = FileDialog.OpenFile("Windows Performance Recorder Profile Files (*.wprp)|*.wprp",
                            Settings.WprpOpenLocation);
                        if (!string.IsNullOrEmpty(file))
                        {
                            Settings.WprpOpenLocation = Path.GetDirectoryName(file);
                            Settings.AddRecentlyOpenedWprp(file);

                            try
                            {
                                var wprp = Etw.Wprp.Load(file);

                                // TODO: Show selector window of profiles and their providers. Allow user to uncheck things first.
                                var selectedProfile = wprp.Profiles[0];
                                var realTimeSession = Etw.EtwTraceSource.CreateRealTimeSession(selectedProfile.ConvertToSessionProfile());

                                _windows.Add(new LogViewerWindow(realTimeSession));
                            }
                            catch (Exception ex)
                            {
                                ShowMessageBox($"Failed to open .WPRP file or start ETW session.\n\n{ex.Message}", "Error", isError: true);
                            }
                        }
                    }

                    IReadOnlyList<string> wprpMru = Settings.GetRecentlyOpenedWprp();
                    if (wprpMru.Count > 0 && ImGui.BeginMenu("Start from recent WPRP file"))
                    {
                        foreach (var file in wprpMru)
                        {
                            if (ImGui.MenuItem(file))
                            {
                                Settings.AddRecentlyOpenedWprp(file);

                                try
                                {
                                    // TODO: Show selector window of profiles and their providers. Allow user to uncheck things first.
                                    var wprp = Etw.Wprp.Load(file);
                                    var realTimeSession = Etw.EtwTraceSource.CreateRealTimeSession(wprp.Profiles[0].ConvertToSessionProfile());

                                    _windows.Add(new LogViewerWindow(realTimeSession));
                                }
                                catch (Exception ex)
                                {
                                    ShowMessageBox($"Failed to open .WPRP file.\n\n{ex.Message}", "Error", isError: true);
                                }
                            }
                        }

                        ImGui.EndMenu();
                    }

                    ImGui.EndMenu();
                }

                ImGui.SetNextItemShortcut((int)(ImGuiKey.L | ImGuiKey.ModAlt), ImGuiInputFlags.RouteGlobal);
                if (ImGui.BeginMenu("Logcat"))
                {
                    if (ImGui.MenuItem("Open Logcat file..."))
                    {
                        string file = FileDialog.OpenFile("Logcat Dump Files (*.txt;*.log)|*.txt;*.log|All Files (*.*)|*.*",
                            Settings.LogcatOpenLocation);
                        if (!string.IsNullOrEmpty(file))
                        {
                            Settings.LogcatOpenLocation = Path.GetDirectoryName(file);
                            try
                            {
                                var logcatFileTraceSource = new Logcat.LogcatFileTraceSource(file);
                                _windows.Add(new LogViewerWindow(logcatFileTraceSource));
                            }
                            catch (Exception ex)
                            {
                                ShowMessageBox($"Failed to open Logcat file.\n\n{ex.Message}", "Error", isError: true);
                            }
                        }
                    }

                    DrawAdbDeviceSections(device =>
                    {
                        if (ImGui.MenuItem("Stream logcat"))
                        {
                            try
                            {
                                var logcatTraceSource = new Logcat.LogcatTraceSource(_adbClient, device);
                                _windows.Add(new LogViewerWindow(logcatTraceSource));
                            }
                            catch (Exception ex)
                            {
                                ShowMessageBox($"Failed to open logcat: {ex.Message}", "Error", isError: true);
                            }
                        }
                    });

                    ImGui.EndMenu();
                }

                ImGui.SetNextItemShortcut((int)(ImGuiKey.P | ImGuiKey.ModAlt), ImGuiInputFlags.RouteGlobal);
                if (ImGui.BeginMenu("Perfetto"))
                {
                    if (ImGui.MenuItem("Open trace file..."))
                    {
                        // TODO: This blocks the render thread
                        string perfettoFilter = string.Join(';', Perfetto.PerfettoTraceSource.FileExtensions.Select(ext => $"*{ext}"));
                        string file = FileDialog.OpenFile($"Perfetto capture file ({perfettoFilter})|{perfettoFilter}",
                            Settings.PerfettoOpenLocation);
                        if (!string.IsNullOrEmpty(file))
                        {
                            Settings.PerfettoOpenLocation = Path.GetDirectoryName(file);
                            try
                            {
                                var tsvTableSource = new Perfetto.PerfettoTraceSource(file);
                                _windows.Add(new LogViewerWindow(tsvTableSource));
                            }
                            catch (Exception ex)
                            {
                                ShowMessageBox($"Failed to open perfetto capture file.\n\n{ex.Message}", "Error", isError: true);
                            }
                        }
                    }

                    IReadOnlyList<string> perfettoConfigMru = Settings.GetRecentlyOpenedPerfettoConfig();
                    DrawAdbDeviceSections(device =>
                    {
                        if (ImGui.MenuItem("Start from config file..."))
                        {
                            // TODO: This blocks the render thread
                            string file = FileDialog.OpenFile($"Perfetto trace config ({PerfettoConfigFileFilter})|{PerfettoConfigFileFilter}",
                                Settings.PerfettoConfigOpenLocation);
                            if (!string.IsNullOrEmpty(file))
                            {
                                Settings.PerfettoConfigOpenLocation = Path.GetDirectoryName(file);
                                OpenLivePerfettoSession(device, file);
                            }
                        }

                        if (perfettoConfigMru.Count > 0 && ImGui.BeginMenu("Start from recent config file"))
                        {
                            foreach (var file in perfettoConfigMru)
                            {
                                if (ImGui.MenuItem(file))
                                {
                                    OpenLivePerfettoSession(device, file);
                                }
                            }

                            ImGui.EndMenu();
                        }
                    });

                    ImGui.EndMenu();
                }

                void LoopHeaderOption(Action<bool, string> callback)
                {
                    foreach (bool withHeader in new[] { true, false })
                    {
                        string headerNote = withHeader ? "header" : "no header";
                        callback(withHeader, headerNote);
                    }
                }

                ImGui.SetNextItemShortcut((int)(ImGuiKey.C | ImGuiKey.ModAlt), ImGuiInputFlags.RouteGlobal);
                if (ImGui.BeginMenu("Csv"))
                {
                    LoopHeaderOption((withHeader, headerNote) =>
                    {
                        if (ImGui.MenuItem($"Open CSV file ({headerNote})..."))
                        {
                            // TODO: This blocks the render thread
                            string file = FileDialog.OpenFile("Comma-Separated Values Files (*.csv)|*.csv",
                                Settings.CsvOpenLocation);
                            if (!string.IsNullOrEmpty(file))
                            {
                                Settings.CsvOpenLocation = Path.GetDirectoryName(file);
                                try
                                {
                                    var csvTableSource = new CsvTableSource(file, withHeader, readInBackground: true);
                                    _windows.Add(new LogViewerWindow(csvTableSource));
                                }
                                catch (Exception ex)
                                {
                                    ShowMessageBox($"Failed to open .CSV file.\n\n{ex.Message}", "Error", isError: true);
                                }
                            }
                        }
                    });

                    ImGui.Separator();

                    LoopHeaderOption((withHeader, headerNote) =>
                    {
                        // NOTE: When Clipboard.ContainsText(TextDataFormat.CommaSeparatedValue) is true, GetText() returns __TSV__ data but GetData(CommaSeparatedValue) will give __CSV__ data.
                        // Excel probably puts both kinds into the keyboard buffer. Right now we don't query this though because CSV data may be copied into the clipboard from other sources which
                        // don't set this format.
                        if (ImGui.MenuItem($"Read CSV from clipboard ({headerNote})"))
                        {
                            try
                            {
                                string clipboardText = ImGui.GetClipboardTextS();
                                var csvTableSource = new CsvTableSource("Clipboard CSV", new StringReader(clipboardText), withHeader, readInBackground: true);
                                _windows.Add(new LogViewerWindow(csvTableSource));
                            }
                            catch (Exception ex)
                            {
                                ShowMessageBox($"Failed to read CSV from clipboard.\n\n{ex.Message}", "Error", isError: true);
                            }
                        }
                    });

                    ImGui.EndMenu();
                }

                ImGui.SetNextItemShortcut((int)(ImGuiKey.T | ImGuiKey.ModAlt), ImGuiInputFlags.RouteGlobal);
                if (ImGui.BeginMenu("Tsv"))
                {
                    LoopHeaderOption((withHeader, headerNote) =>
                    {
                        if (ImGui.MenuItem($"Open TSV file ({headerNote})..."))
                        {
                            // TODO: This blocks the render thread
                            string file = FileDialog.OpenFile("Tab-separated values file (*.tsv)|*.tsv",
                                Settings.TsvOpenLocation);
                            if (!string.IsNullOrEmpty(file))
                            {
                                Settings.TsvOpenLocation = Path.GetDirectoryName(file);
                                try
                                {
                                    var tsvTableSource = new TsvTableSource(file, withHeader, readInBackground: true);
                                    _windows.Add(new LogViewerWindow(tsvTableSource));
                                }
                                catch (Exception ex)
                                {
                                    ShowMessageBox($"Failed to open .TSV file.\n\n{ex.Message}", "Error", isError: true);
                                }
                            }
                        }
                    });

                    ImGui.Separator();

                    LoopHeaderOption((withHeader, headerNote) =>
                    {
                        // NOTE: When Clipboard.ContainsText(TextDataFormat.CommaSeparatedValue) is true, GetText() returns __TSV__ data but GetData(CommaSeparatedValue) will give __CSV__ data.
                        // Excel probably puts both kinds into the keyboard buffer. Right now we don't query this though because CSV data may be copied into the clipboard from other sources which
                        // don't set this format.
                        if (ImGui.MenuItem($"Read TSV from clipboard ({headerNote})"))
                        {
                            try
                            {
                                string clipboardText = ImGui.GetClipboardTextS();
                                var tsvTableSource = new TsvTableSource("Clipboard CSV", new StringReader(clipboardText), withHeader, readInBackground: true);
                                _windows.Add(new LogViewerWindow(tsvTableSource));
                            }
                            catch (Exception ex)
                            {
                                ShowMessageBox($"Failed to read TSV from clipboard.\n\n{ex.Message}", "Error", isError: true);
                            }
                        }
                    });

                    ImGui.EndMenu();
                }

                if (ImGui.BeginMenu("About"))
                {
                    if (ImGui.MenuItem("Open GitHub page"))
                    {
                        Process.Start(new ProcessStartInfo("https://github.com/brycehutchings/InstantTraceViewer") { UseShellExecute = true });

                    }
                    ImGui.EndMenu();
                }

                ImGui.EndMainMenuBar();
            }
        }

        private void DrawAdbDeviceSections(Action<AdbDevice> drawDeviceActions)
        {
            StartAdbDeviceTracking();

            // Updated by a background thread.
            IReadOnlyList<AdbDevice> devices = _adbDevices;
            Exception devicesException = _adbDevicesException;

            if (devicesException != null)
            {
                // TODO: See if adb.exe is in the PATH and offer to start the server.
                ImGui.SeparatorText("Real-time (ADB)");
                ImGui.MenuItem("ADB error", "", false, false);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    ImGui.BeginTooltip();
                    ImGui.TextUnformatted($"ADB error: {devicesException.Message}");
                    ImGui.EndTooltip();
                }
                return;
            }

            if (devices == null)
            {
                ImGui.SeparatorText("Real-time (ADB)");
                ImGui.MenuItem("Connecting to ADB...", "", false, false);
                return;
            }

            if (devices.Count == 0)
            {
                ImGui.SeparatorText("Real-time (ADB)");
                ImGui.MenuItem("No ADB devices found", "", false, false);
                return;
            }

            foreach (var device in devices)
            {
                string label = !string.IsNullOrEmpty(device.Model)
                    ? $"{device.Model} - {device.Serial}"
                    : device.Serial;

                ImGui.PushID(device.Serial);
                ImGui.SeparatorText($"Real-time ({label})");
                drawDeviceActions(device);
                ImGui.PopID();
            }
        }

        private void OpenLivePerfettoSession(AdbDevice device, string configFile)
        {
            Settings.AddRecentlyOpenedPerfettoConfig(configFile);
            try
            {
                var traceConfig = InstantTraceViewer.Perfetto.ProtobufTextFormatParser.Parse<global::Perfetto.Protos.TraceConfig>(File.ReadAllText(configFile));
                var liveTraceSource = new Perfetto.LivePerfettoTraceSource(_adbClient, device, Path.GetFileNameWithoutExtension(configFile), traceConfig);
                _windows.Add(new LogViewerWindow(liveTraceSource));
            }
            catch (Exception ex)
            {
                ShowMessageBox($"Failed to open Perfetto trace config {configFile}.\n\n{ex.Message}", "Error", isError: true);
            }
        }

        private void StartAdbDeviceTracking()
        {
            if (_adbDevicesTask != null)
            {
                return;
            }

            var cancellationToken = _adbDevicesTokenSource.Token;
            _adbDevicesTask = Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        Trace.WriteLine("Querying ADB devices...");
                        // This is a long-running operation that tracks ADB devices asynchronously. It will yield device lists as they are updated.
                        await foreach (var devices in _adbClient.TrackDevicesAsync(cancellationToken))
                        {
                            _adbDevices = devices;
                            _adbDevicesException = null;
                        }

                        Trace.WriteLine("ADB device tracking ended.");
                        _adbDevicesException = new IOException("ADB device tracking disconnected.");
                        _adbDevices = Array.Empty<AdbDevice>();
                    }
                    catch (OperationCanceledException)
                    {
                        // Device tracking is being restarted or the main window is being disposed.
                        Trace.WriteLine("ADB device tracking canceled.");
                        return;
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"ADB device tracking error: {ex}");
                        _adbDevicesException = ex;
                        _adbDevices = Array.Empty<AdbDevice>();
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
            });
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_isDisposed)
            {
                if (disposing)
                {
                    _adbDevicesTokenSource.Cancel();
                    _adbDevicesTokenSource.Dispose();

                    foreach (var window in _windows)
                    {
                        window.Dispose();
                    }
                    _windows.Clear();
                    _openActiveSession.Dispose();
                }

                _isDisposed = true;
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
