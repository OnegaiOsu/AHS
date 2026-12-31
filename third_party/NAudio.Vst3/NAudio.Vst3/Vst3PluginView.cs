using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using NAudio.Vst3.Hosting;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3;

/// <summary>
/// A VST 3® plug-in's embedded editor window (its GUI). Wraps the native <c>IPlugView</c> and
/// the host-side <c>IPlugFrame</c> callback.
/// </summary>
/// <remarks>
/// <para>
/// Windows-only in this release: the view is parented to an <c>HWND</c> supplied by the host UI
/// framework — a WPF <c>HwndHost</c>, a WinForms <c>Control.Handle</c>, or a bare Win32 window.
/// Obtain an instance from <see cref="M:NAudio.Vst3.Vst3Plugin.CreateView" />.
/// </para>
/// <para>
/// <b>Threading.</b> Every member must be called on the host's UI (STA) thread — the same thread
/// that created the view. The VST 3 threading contract forbids touching the editor from the audio
/// thread; violations crash inside plug-in code in ways that masquerade as plug-in bugs but are
/// host bugs. The creating thread is captured at construction and asserted on each entry point.
/// </para>
/// <para>
/// <b>Lifetime.</b> Dispose the view <b>before</b> the owning <see cref="T:NAudio.Vst3.Vst3Plugin" />. The native
/// view is owned by the controller; releasing it after the controller has terminated is undefined.
/// </para>
/// </remarks>
public sealed class Vst3PluginView : IDisposable
{
	private readonly Thread _uiThread;

	private IPlugView? _view;

	private nint _viewPtr;

	private Vst3PlugFrame? _plugFrame;

	private nint _plugFrameUnknown;

	private bool _attached;

	private volatile bool _leaving;

	// AHS: a size asked for on another thread, until the UI thread gets to it.
	private readonly SynchronizationContext? _ui;

	private readonly object _askedLock = new();

	private ViewRect? _asked;

	private int _answering;

	/// <summary>How often a plug-in may ask for another size from within the answer to the last one.</summary>
	private const int MostAnswers = 10;

	/// <summary>
	/// AHS: the plug-in asks for this size (<c>IPlugFrame::resizeView</c>). The host resizes the parent
	/// window and returns the size the plug-in really has there, which the view is then told.
	/// Always on the UI thread, whichever thread the plug-in asked on.
	/// </summary>
	public Func<Vst3ViewSize, Vst3ViewSize>? SizeWanted { get; set; }

	internal Vst3PluginView(nint viewPtr)
	{
		_uiThread = Thread.CurrentThread;
		_ui = SynchronizationContext.Current;
		_viewPtr = viewPtr;
		_view = (IPlugView)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(viewPtr, CreateObjectFlags.UniqueInstance);
		_plugFrame = new Vst3PlugFrame(OnPlugRequestedResize);
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(_plugFrame, CreateComInterfaceFlags.None);
		try
		{
			Guid iid = Vst3StandardInterfaceIds.IPlugFrame;
			int num = Marshal.QueryInterface(orCreateComInterfaceForObject, in iid, out _plugFrameUnknown);
			if (num != 0 || _plugFrameUnknown == IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to QI host-side IPlugFrame (HRESULT 0x{num:X8}).");
			}
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
		_view.SetFrame(_plugFrameUnknown);
	}

	/// <summary>
	/// Embeds the editor in the supplied parent window. Pushes the host's DPI scale to the view
	/// (if the view supports <c>IPlugViewContentScaleSupport</c>) before attaching.
	/// </summary>
	/// <param name="parentHwnd">The parent window handle to host the editor under.</param>
	/// <param name="contentScaleFactor">
	/// The host's DPI scale (1.0 at 96 DPI, 1.25 at 120 DPI, 2.0 at 192 DPI). Critical on
	/// high-DPI displays — without it many editors render at the wrong size.
	/// </param>
	/// <exception cref="T:System.NotSupportedException">The plug-in view does not support HWND embedding.</exception>
	public unsafe void AttachTo(nint parentHwnd, float contentScaleFactor = 1f)
	{
		EnsureUiThread();
		IPlugView plugView = _view ?? throw new ObjectDisposedException("Vst3PluginView");
		if (parentHwnd == IntPtr.Zero)
		{
			throw new ArgumentException("Parent window handle must be non-zero.", "parentHwnd");
		}
		if (_attached)
		{
			throw new InvalidOperationException("View is already attached to a parent window.");
		}
		fixed (byte* type = "HWND\0"u8)
		{
			if (plugView.IsPlatformTypeSupported((nint)type) != 0)
			{
				throw new NotSupportedException("Plug-in view does not support HWND embedding (this release hosts editors on Windows only).");
			}
			TrySetContentScale(contentScaleFactor);
			int num = plugView.Attached(parentHwnd, (nint)type);
			if (num != 0)
			{
				throw new InvalidOperationException($"IPlugView::attached failed (HRESULT 0x{num:X8}).");
			}
		}
		_attached = true;
	}

	/// <summary>Current size the plug-in reports for its editor (<c>IPlugView::getSize</c>).</summary>
	public Vst3ViewSize GetSize()
	{
		EnsureUiThread();
		if ((_view ?? throw new ObjectDisposedException("Vst3PluginView")).GetSize(out var size) != 0)
		{
			return default;
		}
		return new Vst3ViewSize(size.Width, size.Height);
	}

	/// <summary>
	/// <c>true</c> when the plug-in advertises a resizable editor (<c>IPlugView::canResize</c>).
	/// Fixed-size editors return <c>false</c>; the host should not let the user resize the window.
	/// </summary>
	public bool CanResize()
	{
		EnsureUiThread();
		return (_view ?? throw new ObjectDisposedException("Vst3PluginView")).CanResize() == 0;
	}

	/// <summary>
	/// Tells the plug-in the editor was resized by the host (<c>IPlugView::onSize</c>). Call this
	/// when the user resizes the host window, after honouring <see cref="M:NAudio.Vst3.Vst3PluginView.CheckSizeConstraint(System.Int32,System.Int32)" />.
	/// </summary>
	public void SetSize(int width, int height)
	{
		EnsureUiThread();
		IPlugView? plugView = _view ?? throw new ObjectDisposedException("Vst3PluginView");
		ViewRect newSize = new ViewRect
		{
			Left = 0,
			Top = 0,
			Right = width,
			Bottom = height
		};
		plugView.OnSize(ref newSize);
	}

	/// <summary>
	/// Asks the plug-in to clamp a proposed size to one it can actually display
	/// (<c>IPlugView::checkSizeConstraint</c>). Returns the (possibly adjusted) size.
	/// </summary>
	public Vst3ViewSize CheckSizeConstraint(int width, int height)
	{
		EnsureUiThread();
		IPlugView? plugView = _view ?? throw new ObjectDisposedException("Vst3PluginView");
		ViewRect rect = new ViewRect
		{
			Left = 0,
			Top = 0,
			Right = width,
			Bottom = height
		};
		plugView.CheckSizeConstraint(ref rect);
		return new Vst3ViewSize(rect.Width, rect.Height);
	}

	/// <summary>AHS: the plug-in takes the DPI scale, and sizes its editor by it. Known once it is attached.</summary>
	public bool TakesContentScale { get; private set; }

	/// <summary>Pushes an updated DPI scale to the view at runtime (e.g. the window moved monitors).</summary>
	public void SetContentScaleFactor(float factor)
	{
		EnsureUiThread();
		TrySetContentScale(factor);
	}

	/// <summary>
	/// Detaches the editor from its parent window (<c>IPlugView::removed</c>). Call this <b>before</b>
	/// destroying the parent <c>HWND</c> — the SDK requires the view be removed while its parent is
	/// still valid. Idempotent and also invoked by <see cref="M:NAudio.Vst3.Vst3PluginView.Dispose" />; safe to call if never
	/// attached.
	/// </summary>
	public void Detach()
	{
		EnsureUiThread();
		if (_view != null && _attached)
		{
			// AHS: noted before the call. A plug-in may let messages in meanwhile, and removed() comes once.
			_attached = false;
			_leaving = true;
			try
			{
				_view.Removed();
			}
			catch
			{
			}
		}
	}

	private void OnPlugRequestedResize(ViewRect rect)
	{
		if (_leaving)
		{
			return;
		}
		if (Thread.CurrentThread != _uiThread)
		{
			// Nothing is waited for: this thread may hold what the UI thread waits for. Of several sizes the last one counts.
			lock (_askedLock)
			{
				bool coming = _asked is not null;
				_asked = rect;
				if (coming)
				{
					return;
				}
			}
			_ui?.Post(_ => AnswerOtherThread(), null);
			return;
		}
		lock (_askedLock)
		{
			_asked = null;
		}
		Answer(rect);
	}

	private void AnswerOtherThread()
	{
		ViewRect? rect;
		lock (_askedLock)
		{
			rect = _asked;
			_asked = null;
		}
		if (rect is { } wanted && !_leaving)
		{
			Answer(wanted);
		}
	}

	private void Answer(ViewRect rect)
	{
		// A plug-in may ask again as it is told. One that never agrees would go on until the stack is full.
		if (_answering >= MostAnswers)
		{
			return;
		}
		_answering++;
		try
		{
			Vst3ViewSize size = new Vst3ViewSize(rect.Width, rect.Height);
			size = SizeWanted?.Invoke(size) ?? size;
			if (_leaving)
			{
				return;
			}
			ViewRect newSize = rect;
			newSize.Right = rect.Left + size.Width;
			newSize.Bottom = rect.Top + size.Height;
			_view?.OnSize(ref newSize);
		}
		finally
		{
			_answering--;
		}
	}

	private void TrySetContentScale(float factor)
	{
		if (_viewPtr == IntPtr.Zero)
		{
			return;
		}
		Guid iid = Vst3StandardInterfaceIds.IPlugViewContentScaleSupport;
		if (Marshal.QueryInterface(_viewPtr, in iid, out var ppv) != 0 || ppv == IntPtr.Zero)
		{
			return;
		}
		try
		{
			IPlugViewContentScaleSupport plugViewContentScaleSupport = (IPlugViewContentScaleSupport)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(ppv, CreateObjectFlags.UniqueInstance);
			TakesContentScale = plugViewContentScaleSupport.SetContentScaleFactor(factor) == 0;
			((ComObject)(object)plugViewContentScaleSupport).FinalRelease();
		}
		finally
		{
			Marshal.Release(ppv);
		}
	}

	private void EnsureUiThread()
	{
		if (Thread.CurrentThread != _uiThread)
		{
			throw new InvalidOperationException("A plug-in's view is used on the thread that made it only.");
		}
	}

	/// <inheritdoc />
	public void Dispose()
	{
		if (_view != null)
		{
			Detach();
			_leaving = true;
			IPlugView view = _view;
			_view = null;
			try
			{
				view.SetFrame(IntPtr.Zero);
			}
			catch
			{
			}
			((ComObject)(object)view).FinalRelease();
		}
		if (_viewPtr != IntPtr.Zero)
		{
			Marshal.Release(_viewPtr);
			_viewPtr = IntPtr.Zero;
		}
		if (_plugFrameUnknown != IntPtr.Zero)
		{
			Marshal.Release(_plugFrameUnknown);
			_plugFrameUnknown = IntPtr.Zero;
		}
		_plugFrame = null;
	}
}
