using System;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using PlxFlow.Services.WireGuard;
using Windows.Devices.Enumeration;
using Windows.Graphics.Display;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Capture;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace PlxFlow.Views
{
    public sealed partial class QrScannerOverlay : UserControl
    {
        private static readonly Guid RotationKey = new Guid("C380465D-2271-428C-9B83-ECEA3B4A85C1");

        private MediaCapture _capture;
        private CancellationTokenSource _scanCts;
        private int _previewWidth = 640;
        private int _previewHeight = 480;
        private bool _torchOn;

        public event Action<string> ConfigScanned;

        /// <summary>
        /// What to look for: the title shown, a test for the codes to accept, and the message for any other.
        /// Without one the scanner looks for a WireGuard config.
        /// </summary>
        public void LookFor(string title, Func<string, bool> accepts, string otherCode)
        {
            TvQrTitle.Text = title;
            _accepts = accepts;
            _otherCode = otherCode;
        }

        private Func<string, bool> _accepts;
        private string _otherCode;
        public event Action Cancelled;

        public QrScannerOverlay()
        {
            this.InitializeComponent();
        }

        public async Task StartAsync()
        {
            await StopAsync();
            Visibility = Visibility.Visible;
            TvQrStatus.Text = "Starting camera...";
            BtnTorch.Visibility = Visibility.Collapsed;
            _torchOn = false;

            try
            {
                var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
                var cam = devices.FirstOrDefault(d => d.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Back)
                          ?? devices.FirstOrDefault();
                if (cam == null)
                {
                    TvQrStatus.Text = "No camera device found.";
                    return;
                }

                var capture = new MediaCapture();
                await capture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = cam.Id,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu
                });
                _capture = capture;

                // Pick crisp 640..1280 video preview resolution for reliable QR decoding
                var props = capture.VideoDeviceController
                    .GetAvailableMediaStreamProperties(MediaStreamType.VideoPreview)
                    .OfType<VideoEncodingProperties>()
                    .Where(p => p.Width >= 640 && p.Width <= 1280)
                    .OrderBy(p => p.Width)
                    .FirstOrDefault();

                if (props != null)
                {
                    _previewWidth = (int)props.Width;
                    _previewHeight = (int)props.Height;
                    try { await capture.VideoDeviceController.SetMediaStreamPropertiesAsync(MediaStreamType.VideoPreview, props); } catch { }
                }

                int rotDeg = GetPreviewRotationDegrees(cam);
                try
                {
                    var activeProps = capture.VideoDeviceController.GetMediaStreamProperties(MediaStreamType.VideoPreview);
                    activeProps.Properties[RotationKey] = rotDeg;
                    await capture.SetEncodingPropertiesAsync(MediaStreamType.VideoPreview, activeProps, null);
                }
                catch { }

                PreviewControl.Source = capture;
                await capture.StartPreviewAsync();

                try
                {
                    var fc = capture.VideoDeviceController.FocusControl;
                    if (fc.Supported)
                    {
                        var mode = fc.SupportedFocusModes.Contains(FocusMode.Continuous) ? FocusMode.Continuous : FocusMode.Auto;
                        var range = fc.SupportedFocusRanges.Contains(AutoFocusRange.Macro) ? AutoFocusRange.Macro : AutoFocusRange.Normal;
                        fc.Configure(new FocusSettings { Mode = mode, AutoFocusRange = range });
                        await fc.FocusAsync();
                    }
                }
                catch { }

                try
                {
                    if (capture.VideoDeviceController.TorchControl.Supported)
                        BtnTorch.Visibility = Visibility.Visible;
                }
                catch { }

                TvQrStatus.Text = _accepts != null ? "Scanning..." : "Scanning for WireGuard QR code...";
                _scanCts = new CancellationTokenSource();
                _ = ScanLoopAsync(_scanCts.Token);
            }
            catch (Exception ex)
            {
                TvQrStatus.Text = $"Camera error: {ex.Message}";
            }
        }

        public async Task StopAsync()
        {
            try { _scanCts?.Cancel(); } catch { }
            _scanCts = null;

            var cap = _capture;
            _capture = null;
            if (cap != null)
            {
                try
                {
                    if (cap.VideoDeviceController.TorchControl.Supported)
                        cap.VideoDeviceController.TorchControl.Enabled = false;
                }
                catch { }
                try { PreviewControl.Source = null; } catch { }
                try { await cap.StopPreviewAsync(); } catch { }
                try { cap.Dispose(); } catch { }
            }
            Visibility = Visibility.Collapsed;
        }

        private async Task ScanLoopAsync(CancellationToken ct)
        {
            byte[] buf = null;
            while (!ct.IsCancellationRequested && _capture != null)
            {
                try
                {
                    await Task.Delay(250, ct);
                    var cap = _capture;
                    if (cap == null || ct.IsCancellationRequested) break;

                    using (var frame = new VideoFrame(BitmapPixelFormat.Bgra8, _previewWidth, _previewHeight))
                    {
                        var result = await cap.GetPreviewFrameAsync(frame);
                        var bmp = result?.SoftwareBitmap;
                        if (bmp == null) continue;

                        int w = bmp.PixelWidth;
                        int h = bmp.PixelHeight;
                        int needed = w * h * 4;
                        if (buf == null || buf.Length != needed) buf = new byte[needed];
                        bmp.CopyToBuffer(buf.AsBuffer());

                        string qrText = await Task.Run(() => WgQrHelper.DecodeQrFromBgra32(buf, w, h), ct);
                        if (!string.IsNullOrWhiteSpace(qrText))
                        {
                            if (_accepts != null)
                            {
                                if (_accepts(qrText))
                                {
                                    await StopAsync();
                                    ConfigScanned?.Invoke(qrText);
                                    return;
                                }
                                TvQrStatus.Text = _otherCode;
                                continue;
                            }
                            var cfg = WireGuardConfig.Parse(qrText);
                            if (cfg.IsValid)
                            {
                                await StopAsync();
                                ConfigScanned?.Invoke(qrText);
                                return;
                            }
                            TvQrStatus.Text = $"QR found, not valid WireGuard config ({cfg.ValidationError})";
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch { }
            }
        }

        private static int GetPreviewRotationDegrees(DeviceInformation cam)
        {
            int sensorAngle = cam.EnclosureLocation != null ? (int)cam.EnclosureLocation.RotationAngleInDegreesClockwise : 90;
            int displayAngle = 0;
            try
            {
                switch (DisplayInformation.GetForCurrentView().CurrentOrientation)
                {
                    case DisplayOrientations.Landscape: displayAngle = 90; break;
                    case DisplayOrientations.PortraitFlipped: displayAngle = 180; break;
                    case DisplayOrientations.LandscapeFlipped: displayAngle = 270; break;
                    default: displayAngle = 0; break;
                }
            }
            catch { }
            return (sensorAngle - displayAngle + 360) % 360;
        }

        private async void PreviewControl_Tapped(object sender, TappedRoutedEventArgs e)
        {
            try
            {
                var fc = _capture?.VideoDeviceController?.FocusControl;
                if (fc != null && fc.Supported) await fc.FocusAsync();
            }
            catch { }
        }

        private void Torch_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var tc = _capture?.VideoDeviceController?.TorchControl;
                if (tc != null && tc.Supported)
                {
                    _torchOn = !_torchOn;
                    tc.Enabled = _torchOn;
                }
            }
            catch { }
        }

        private async void Cancel_Click(object sender, RoutedEventArgs e)
        {
            await StopAsync();
            Cancelled?.Invoke();
        }
    }
}
