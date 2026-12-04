using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SoraDrive.UI;

/// <summary>
/// Loops a local MP4 video into a WPF <see cref="WriteableBitmap"/> using Windows Media Foundation
/// (<c>mfreadwrite.dll</c>), avoiding legacy Windows Media Player (<c>wmp.dll</c>) dependencies.
/// </summary>
internal sealed class VideoBackdropRenderer : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupNoSocket = 0x1;
    private const uint MfSourceReaderFirstVideoStream = 0xFFFFFFFC;
    private const uint MfSourceReaderFlagEndOfStream = 0x00000002;

    // MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING handles YUV->RGB32 via modern MFT without legacy DSPs
    private static readonly Guid MfSourceReaderEnableAdvancedVideoProcessing = new("0F81DA2C-B537-4672-A8B2-A681B17307A3");
    private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MfMtFrameRate = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    private static readonly Guid MfMtDefaultStride = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatRgb32 = new("00000016-0000-0010-8000-00AA00389B71");

    private readonly Dispatcher _dispatcher;
    private readonly System.Windows.Controls.Image _targetImage;
    private readonly string _videoPath;
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _visibleGate = new(true);
    private Thread? _workerThread;
    private WriteableBitmap? _bitmap;

    public VideoBackdropRenderer(System.Windows.Controls.Image targetImage, string videoPath)
    {
        _targetImage = targetImage;
        _dispatcher = targetImage.Dispatcher;
        _videoPath = videoPath;
    }

    public void Start()
    {
        if (!File.Exists(_videoPath)) return;
        _workerThread = new Thread(DecodeLoop)
        {
            IsBackground = true,
            Name = "SoraDrive.VideoBackdrop"
        };
        _workerThread.SetApartmentState(ApartmentState.MTA);
        _workerThread.Start();
    }

    public void SetPaused(bool paused)
    {
        if (paused)
            _visibleGate.Reset();
        else
            _visibleGate.Set();
    }

    private void DecodeLoop()
    {
        bool mfStarted = false;
        IMFAttributes? attrs = null;
        IMFSourceReader? reader = null;
        IMFMediaType? rgbType = null;
        IMFMediaType? currentType = null;

        try
        {
            ThrowIfFailed(MFStartup(MfVersion, MfStartupNoSocket), "MFStartup");
            mfStarted = true;

            ThrowIfFailed(MFCreateAttributes(out attrs, 1), "MFCreateAttributes");
            var enableProc = MfSourceReaderEnableAdvancedVideoProcessing;
            ThrowIfFailed(attrs.SetUINT32(ref enableProc, 1), "SetUINT32(ENABLE_ADVANCED_VIDEO_PROCESSING)");

            ThrowIfFailed(MFCreateSourceReaderFromURL(_videoPath, attrs, out reader), "MFCreateSourceReaderFromURL");

            ThrowIfFailed(MFCreateMediaType(out rgbType), "MFCreateMediaType");
            var majorKey = MfMtMajorType;
            var videoGuid = MfMediaTypeVideo;
            ThrowIfFailed(rgbType.SetGUID(ref majorKey, ref videoGuid), "SetGUID(MajorType)");
            var subKey = MfMtSubtype;
            var rgb32Guid = MfVideoFormatRgb32;
            ThrowIfFailed(rgbType.SetGUID(ref subKey, ref rgb32Guid), "SetGUID(RGB32)");

            ThrowIfFailed(reader.SetCurrentMediaType(MfSourceReaderFirstVideoStream, IntPtr.Zero, rgbType), "SetCurrentMediaType(RGB32)");
            ThrowIfFailed(reader.GetCurrentMediaType(MfSourceReaderFirstVideoStream, out currentType), "GetCurrentMediaType");

            var sizeKey = MfMtFrameSize;
            ThrowIfFailed(currentType.GetUINT64(ref sizeKey, out ulong packedSize), "GetUINT64(FrameSize)");
            int width = (int)(packedSize >> 32);
            int height = (int)(packedSize & 0xFFFFFFFF);
            if (width <= 0 || height <= 0) return;

            double fps = 30.0;
            var rateKey = MfMtFrameRate;
            if (currentType.GetUINT64(ref rateKey, out ulong packedRate) == 0)
            {
                uint num = (uint)(packedRate >> 32);
                uint den = (uint)(packedRate & 0xFFFFFFFF);
                if (den > 0 && num > 0)
                    fps = Math.Clamp((double)num / den, 10.0, 60.0);
            }

            int defaultStride = width * 4;
            var strideKey = MfMtDefaultStride;
            if (currentType.GetUINT32(ref strideKey, out uint rawStride) == 0 && rawStride != 0)
                defaultStride = unchecked((int)rawStride);

            int outWidth = Math.Max(1, width / 2);
            int outHeight = Math.Max(1, height / 2);
            byte[] frontBytes = new byte[outWidth * outHeight * 4];
            byte[] backBytes = new byte[outWidth * outHeight * 4];
            int uiRenderPending = 0;

            Log($"BackdropVideo active ({width}x{height} -> {outWidth}x{outHeight} @ {fps:0.#} fps)");
            _dispatcher.Invoke(() =>
            {
                _bitmap = new WriteableBitmap(outWidth, outHeight, 96, 96, PixelFormats.Bgr32, null);
                _targetImage.Source = _bitmap;
            });

            int frameIntervalMs = Math.Max(50, (int)Math.Round(1000.0 / fps));
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            long nextFrameDueMs = 0;

            while (!_cts.IsCancellationRequested)
            {
                _visibleGate.Wait(_cts.Token);

                int hr = reader.ReadSample(
                    MfSourceReaderFirstVideoStream,
                    0,
                    out _,
                    out uint streamFlags,
                    out _,
                    out IMFSample? sample);

                if (hr < 0)
                {
                    Log($"BackdropVideo ReadSample HRESULT=0x{hr:X8}");
                    break;
                }

                if ((streamFlags & MfSourceReaderFlagEndOfStream) != 0)
                {
                    if (sample is not null) Marshal.ReleaseComObject(sample);
                    var guidNull = Guid.Empty;
                    var zeroPos = new PropVariant { vt = 20, hVal = 0 }; // VT_I8 = 20
                    reader.SetCurrentPosition(ref guidNull, ref zeroPos);
                    nextFrameDueMs = stopwatch.ElapsedMilliseconds;
                    continue;
                }

                if (sample is not null)
                {
                    try
                    {
                        if (Volatile.Read(ref uiRenderPending) == 0 &&
                            sample.ConvertToContiguousBuffer(out IMFMediaBuffer buffer) == 0)
                        {
                            try
                            {
                                if (buffer.Lock(out IntPtr ptr, out _, out uint currentLen) == 0)
                                {
                                    try
                                    {
                                        CopyHalfResFrame(ptr, (int)currentLen, width, height, defaultStride, outWidth, outHeight, backBytes);
                                    }
                                    finally
                                    {
                                        buffer.Unlock();
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(buffer);
                            }

                            if (!_cts.IsCancellationRequested &&
                                _bitmap is not null &&
                                Interlocked.CompareExchange(ref uiRenderPending, 1, 0) == 0)
                            {
                                (frontBytes, backBytes) = (backBytes, frontBytes);
                                byte[] frameToRender = frontBytes;
                                _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                                {
                                    try
                                    {
                                        if (_cts.IsCancellationRequested || _bitmap is null) return;
                                        _bitmap.Lock();
                                        try
                                        {
                                            Marshal.Copy(frameToRender, 0, _bitmap.BackBuffer, frameToRender.Length);
                                            _bitmap.AddDirtyRect(new Int32Rect(0, 0, outWidth, outHeight));
                                        }
                                        finally
                                        {
                                            _bitmap.Unlock();
                                        }
                                    }
                                    finally
                                    {
                                        Interlocked.Exchange(ref uiRenderPending, 0);
                                    }
                                });
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(sample);
                    }
                }

                nextFrameDueMs += frameIntervalMs;
                int sleepMs = (int)(nextFrameDueMs - stopwatch.ElapsedMilliseconds);
                if (sleepMs > 1)
                    Thread.Sleep(Math.Min(sleepMs, 100));
                else if (sleepMs < -250)
                    nextFrameDueMs = stopwatch.ElapsedMilliseconds;
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
        catch (Exception ex)
        {
            Log($"BackdropVideo decoder error: {ex}");
        }
        finally
        {
            if (currentType is not null) Marshal.ReleaseComObject(currentType);
            if (rgbType is not null) Marshal.ReleaseComObject(rgbType);
            if (reader is not null) Marshal.ReleaseComObject(reader);
            if (attrs is not null) Marshal.ReleaseComObject(attrs);
            if (mfStarted) MFShutdown();
        }
    }

    private static unsafe void CopyHalfResFrame(
        IntPtr srcPtr,
        int srcLength,
        int srcWidth,
        int srcHeight,
        int stride,
        int dstWidth,
        int dstHeight,
        byte[] dest)
    {
        int absStride = Math.Abs(stride);
        if (absStride < srcWidth * 4) absStride = srcWidth * 4;

        byte* pSrcBase = (byte*)srcPtr;
        fixed (byte* pDstBase = dest)
        {
            for (int y = 0; y < dstHeight; y++)
            {
                int srcY = Math.Min(srcHeight - 1, y * 2);
                int rowIndex = stride < 0 ? (srcHeight - 1 - srcY) : srcY;
                int rowOffset = rowIndex * absStride;
                if (rowOffset + srcWidth * 4 > srcLength) break;

                uint* pSrcRow = (uint*)(pSrcBase + rowOffset);
                uint* pDstRow = (uint*)(pDstBase + (y * dstWidth * 4));
                for (int x = 0; x < dstWidth; x++)
                {
                    pDstRow[x] = pSrcRow[x * 2];
                }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _visibleGate.Set();
        _workerThread?.Join(500);
        _cts.Dispose();
        _visibleGate.Dispose();
    }

    private static void ThrowIfFailed(int hr, string call)
    {
        if (hr < 0)
            throw new COMException($"{call} failed with HRESULT 0x{hr:X8}", hr);
    }

    private static void Log(string message)
    {
        try
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SoraDrive",
                "app.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string pwszURL,
        IMFAttributes? pAttributes,
        out IMFSourceReader ppSourceReader);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public long hVal;
        public long padding;
    }

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(ref Guid guidTimeFormat, ref PropVariant varPosition);
        [PreserveSig] int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, ref Guid guidAttribute, out PropVariant pvarAttribute);
    }
}
