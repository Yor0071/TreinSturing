using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TreinSturing.Application;
using TreinSturing.Configuration;
using TreinSturing.Domain;
using TreinSturing.Infrastructure;

namespace TreinSturing
{
    public partial class RunForm : Form
    {
        private CancellationTokenSource _cts;
        private Task _runTask;

        private ProgForm _progForm;

        private AppSettings _settings;
        private ILogSink _logSink;
        private IPlcReader _plcReader;
        private ITrainController _trainController;
        private TrainSyncService _trainSyncService;

        // Alleen uitlezen. De test gebruikt de bekende mfx-ID van loc 24.
        private const ushort Loc24Id = 0x4005;
        private const int CvTimeoutMs = 10000;
        private readonly Button _allButton = new Button();
        private readonly Button _cvButton = new Button();

        private async void CvButton_Click(object sender, EventArgs e)
        {
            if (_cts != null || _runTask != null) return;

            _allButton.Enabled = _cvButton.Enabled = false;
            RunButton.Enabled = false;
            StopButton.Enabled = true;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            try
            {
                var cs2 = new IPEndPoint(IPAddress.Parse(_settings.Cs2Host), _settings.Cs2Port);
                Log($"Loc 24 (0x{Loc24Id:X4}) via {cs2} - alleen uitlezen");
                using (var udp = new UdpClient(15730))
                {
                    // Blokgrenzen uit de uitgelezen tabel van deze loc (CV 4).
                    int[] starts = { 0, 12, 20, 64, 176, 196, 300, 312, 336, 360 };
                    bool full = sender == _allButton;
                    var headers = new byte[starts.Length][];
                    int failures = 0, hits = 0, volumeTypes = 0, checkedCount = 0;
                    Log(full ? "Brede scan van de parameters op index 1." : "Zoeken naar het geluidsblok.");
                    for (int i = 0; i < starts.Length; i++)
                    {
                        int start = starts[i];
                        byte[] h = await ReadCvAsync(udp, cs2, start, 2, token);
                        if (h == null)
                        {
                            failures++;
                            Log($"CV {start}: blok niet leesbaar. Ik ga verder.");
                            continue;
                        }
                        Log($"CV {start}: kop {h[0]:X2} {h[1]:X2}");
                        if (h[0] == 1) headers[i] = h;
                        else Log($"CV {start}: onbekende blokopbouw.");
                    }

                    // Eerst het geluidsblok. In de brede scan volgen de andere blokken.
                    for (int pass = 0; pass < 2; pass++)
                    {
                        for (int i = 0; i < starts.Length; i++)
                        {
                            byte[] h = headers[i];
                            int start = starts[i];
                            bool sound = h != null && h[1] == 8;
                            if ((pass == 0) != sound) continue;
                            if (!full && !sound && start != 300) continue;

                            int end;
                            if (i + 1 < starts.Length)
                                end = starts[i + 1];
                            else
                            {
                                byte[] info = await ReadCvAsync(udp, cs2, start, 6, token);
                                if (info == null || info[0] != 1 || info[4] == 0 || info[5] == 0)
                                {
                                    Log($"CV {start}: bloklengte onbekend, overgeslagen.");
                                    failures++;
                                    continue;
                                }
                                end = Math.Min(1024, start + 1 + info[4] * info[5]);
                            }
                            Log($"Controle CV {start + 1} t/m {end - 1}.");
                            for (int cv = start + 1; cv < end; cv++)
                            {
                                byte[] pair = await ReadCvAsync(udp, cs2, cv, 2, token);
                                if (pair == null)
                                {
                                    failures++;
                                    Log($"CV {cv}: geen volledige waarde (DLC 6).");
                                    continue;
                                }
                                checkedCount++;
                                bool volume = sound && pair[0] == 0x10;
                                if (pair[1] == 150) hits++;
                                if (volume) volumeTypes++;
                                if (volume || pair[1] == 150 || sound || cv == 301)
                                {
                                    string label = volume ? "VOLUMETYPE" :
                                        pair[1] == 150 ? "Treffer zonder volumebevestiging" : "Parameter";
                                    Log($"{label} | blok {start}, CV {cv}, type 0x{pair[0]:X2}, index 1 = {pair[1]} (0x{pair[1]:X2})");
                                }
                                if (volume && pair[1] == 150)
                                    Log($"MATCH: geluidsblok 08, type 10, CV {cv}, index 1 = 150.");
                            }
                        }
                    }
                    Log($"Klaar. Gelezen: {checkedCount}, waarde 150: {hits}, volumetype: {volumeTypes}, leesfouten: {failures}.");
                    if (volumeTypes == 0) Log("Volumeadres nog niet bevestigd.");
                }
            }
            catch (OperationCanceledException)
            {
                Log("CV-test geannuleerd.");
            }
            catch (Exception ex)
            {
                Log("CV-test gestopt. " + ex.Message);
            }
            finally
            {
                ResetRunState();
            }
        }

        private async Task<byte[]> ReadCvAsync(
            UdpClient udp, IPEndPoint cs2, int cv, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // Eén Read Config per keer, vanaf index 0. Nooit Write Config.
            byte[] request =
            {
                0x00, 0x0E, 0x8B, 0x52, 0x07,
                0x00, 0x00, (byte)(Loc24Id >> 8), (byte)(Loc24Id & 255),
                (byte)(cv >> 8), (byte)(cv & 255), (byte)count, 0x00
            };
            await udp.SendAsync(request, request.Length, cs2);
            var values = new byte[count];
            var received = new bool[count];
            bool failed = false;
            int remaining = count;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < CvTimeoutMs)
            {
                token.ThrowIfCancellationRequested();
                if (udp.Available == 0)
                {
                    await Task.Delay(20, token);
                    continue;
                }
                var reply = await udp.ReceiveAsync();
                byte[] p = reply.Buffer;
                if (!reply.RemoteEndPoint.Address.Equals(cs2.Address) ||
                    p.Length != 13 || (p[0] & 1) != 0 || p[1] != 0x0F ||
                    (p[4] != 6 && p[4] != 7) ||
                    p[5] != 0 || p[6] != 0 || ((p[7] << 8) | p[8]) != Loc24Id)
                    continue;
                int address = ((p[9] & 3) << 8) | p[10];
                int index = p[9] >> 2;
                if (address != cv || index >= count || received[index]) continue;
                received[index] = true;
                if (p[4] == 6) failed = true;
                else values[index] = p[11];
                if (--remaining == 0) return failed ? null : values;
            }
            throw new TimeoutException($"CV {cv}: na 10 seconden ontbreken {remaining} antwoorden.");
        }

        public RunForm()
        {
            InitializeComponent();
            _cvButton.Text = "CV uitlezen";
            _cvButton.Name = "CvReadButton";
            _cvButton.AutoSize = true;
            _cvButton.SetBounds(StopButton.Right + 8, StopButton.Top, 130, StopButton.Height);
            _cvButton.Click += CvButton_Click;
            Controls.Add(_cvButton);
            _allButton.Text = "Alle blokken (index 1)";
            _allButton.AutoSize = true;
            _allButton.SetBounds(_cvButton.Right + 8, StopButton.Top, 180, StopButton.Height);
            _allButton.Click += CvButton_Click;
            Controls.Add(_allButton);
            StopButton.Enabled = false;
        }

        private void RunForm_Load(object sender, EventArgs e)
        {
            _settings = AppSettings.Load();

            _logSink = new DelegateLogSink(Log, Log);
            _plcReader = new Snap7PlcReader();
            _trainController = TrainControllerFactory.Create(_settings, _logSink);
            _trainSyncService = new TrainSyncService(_plcReader, _trainController, _settings, _logSink);

            Log($"Applicatie gestart. ControllerType = {_settings.ControllerType}");
        }

        private void Log(string msg)
        {
            if (IsDisposed || Disposing) return;
            var tb = Controls["textLog"] as TextBox;
            if (tb == null) return;

            var line = $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}";

            if (tb.InvokeRequired)
            {
                tb.BeginInvoke((Action)(() => tb.AppendText(line)));
            }
            else
            {
                tb.AppendText(line);
            }
        }

        private void ProgButton_Click(object sender, EventArgs e)
        {
            if (_progForm == null || _progForm.IsDisposed)
                _progForm = new ProgForm();

            _progForm.Show();
            _progForm.BringToFront();
        }

        private void RunButton_Click(object sender, EventArgs e)
        {
            if (_runTask != null || _cts != null)
                return;

            RunButton.Enabled = false;
            StopButton.Enabled = true;

            _cts = new CancellationTokenSource();
            _allButton.Enabled = _cvButton.Enabled = false;
            _runTask = RunAsync(_cts.Token);
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await Task.Yield();
                await _trainSyncService.RunAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Log("Run geannuleerd.");
            }
            catch (Exception ex)
            {
                Log("Run fout: " + ex.Message);
            }
            finally
            {
                try
                {
                    await _trainSyncService.StopAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Log("Stop fout: " + ex.Message);
                }

                ResetRunState();
            }
        }

        private void StopButton_Click(object sender, EventArgs e)
        {
            StopRun();
        }

        private void StopRun()
        {
            try
            {
                _cts?.Cancel();
            }
            catch
            {
            }
        }

        private void ResetRunState()
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)ResetRunState);
                return;
            }

            _cts?.Dispose();
            _cts = null;
            _runTask = null;

            if (IsDisposed || Disposing) return;
            _allButton.Enabled = _cvButton.Enabled = true;
            RunButton.Enabled = true;
            StopButton.Enabled = false;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try
            {
                _cts?.Cancel();
            }
            catch
            {
            }

            base.OnFormClosing(e);
        }
    }
}
