using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// Host-side managed implementation of <see cref="T:NAudio.Vst3.Interop.IParameterChanges" /> — the per-block bundle of
/// per-parameter automation queues handed to the plug-in via <c>ProcessData::inputParameterChanges</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each block, the host calls <see cref="M:NAudio.Vst3.Hosting.Vst3HostParameterChanges.BeginBlock" /> to recycle the previous block's active
/// queues back into the pool, then <see cref="M:NAudio.Vst3.Hosting.Vst3HostParameterChanges.AcquireQueue(System.UInt32)" /> for every parameter that changed.
/// The plug-in reads the queues during <c>process</c>; nothing on the host side touches them
/// while the audio call is in flight.
/// </para>
/// <para>
/// Native <c>IParamValueQueue*</c> pointers are produced once per managed queue, cached for the
/// lifetime of <see cref="T:NAudio.Vst3.Hosting.Vst3HostParameterChanges" />, and released in <see cref="M:NAudio.Vst3.Hosting.Vst3HostParameterChanges.Dispose" />.
/// </para>
/// </remarks>
[GeneratedComClass]
internal sealed partial class Vst3HostParameterChanges : IParameterChanges, IDisposable
{
	private readonly List<Vst3HostParamValueQueue> _active = new List<Vst3HostParamValueQueue>();

	private readonly List<Vst3HostParamValueQueue> _pool = new List<Vst3HostParamValueQueue>();

	private readonly Dictionary<Vst3HostParamValueQueue, nint> _queuePtrs = new Dictionary<Vst3HostParamValueQueue, nint>(ReferenceEqualityComparer.Instance);

	private bool _disposed;

	/// <summary>AHS: makes the first queues (and their native pointers) up front, so the audio thread does not.</summary>
	public void Reserve(int queues)
	{
		_active.EnsureCapacity(queues);
		_pool.EnsureCapacity(queues);
		while (_pool.Count + _active.Count < queues)
		{
			Vst3HostParamValueQueue queue = new Vst3HostParamValueQueue();
			EnsureNativePointer(queue);
			_pool.Add(queue);
		}
	}

	/// <summary>
	/// Pulls a queue out of the pool (or allocates a new one) configured for the given parameter
	/// id. Caller follows up with <see cref="M:NAudio.Vst3.Hosting.Vst3HostParamValueQueue.Append(System.Int32,System.Double)" /> for each point.
	/// </summary>
	public Vst3HostParamValueQueue AcquireQueue(uint parameterId)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		// AHS: one queue per parameter and block, as IParameterChanges asks (3.3.0 made one per change).
		for (int i = 0; i < _active.Count; i++)
		{
			if (_active[i].GetParameterId() == parameterId)
			{
				return _active[i];
			}
		}
		Vst3HostParamValueQueue vst3HostParamValueQueue;
		if (_pool.Count > 0)
		{
			List<Vst3HostParamValueQueue> pool = _pool;
			vst3HostParamValueQueue = pool[pool.Count - 1];
			_pool.RemoveAt(_pool.Count - 1);
		}
		else
		{
			vst3HostParamValueQueue = new Vst3HostParamValueQueue();
			EnsureNativePointer(vst3HostParamValueQueue);
		}
		vst3HostParamValueQueue.Configure(parameterId);
		_active.Add(vst3HostParamValueQueue);
		return vst3HostParamValueQueue;
	}

	/// <summary>Recycles last block's active queues back into the pool for reuse.</summary>
	public void BeginBlock()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_active.Count != 0)
		{
			_pool.AddRange(_active);
			_active.Clear();
		}
	}

	public int GetParameterCount()
	{
		return _active.Count;
	}

	/// <summary>AHS: what the plug-in reported in a block, for the host: the parameter and its last value there. False: it gave no value.</summary>
	internal bool TryGetLast(int index, out uint id, out double value)
	{
		Vst3HostParamValueQueue queue = _active[index];
		id = queue.GetParameterId();
		return queue.GetPoint(queue.GetPointCount() - 1, out _, out value) == 0;
	}

	public nint GetParameterData(int index)
	{
		if ((uint)index >= (uint)_active.Count)
		{
			return IntPtr.Zero;
		}
		return _queuePtrs[_active[index]];
	}

	/// <summary>
	/// Plug-in-facing: used when this object is the <c>outputParameterChanges</c> of a process call. Returns the queue for
	/// <paramref name="id"/> (an existing one if the plug-in asked before in this block). 3.3.0 returned null, which FabFilter
	/// plug-ins (Twin 3) dereference without a check: access violation in process().
	/// </summary>
	public nint AddParameterData(in uint id, out int index)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		for (int i = 0; i < _active.Count; i++)
		{
			if (_active[i].GetParameterId() == id)
			{
				index = i;
				return _queuePtrs[_active[i]];
			}
		}
		Vst3HostParamValueQueue queue = AcquireQueue(id);
		index = _active.Count - 1;
		return _queuePtrs[queue];
	}

	private void EnsureNativePointer(Vst3HostParamValueQueue queue)
	{
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(queue, CreateComInterfaceFlags.None);
		try
		{
			Guid iid = Vst3StandardInterfaceIds.IParamValueQueue;
			int num = Marshal.QueryInterface(orCreateComInterfaceForObject, in iid, out var ppv);
			if (num != 0 || ppv == IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to QI Vst3HostParamValueQueue for IParamValueQueue (HRESULT 0x{num:X8}).");
			}
			_queuePtrs[queue] = ppv;
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		foreach (nint value in _queuePtrs.Values)
		{
			if (value != IntPtr.Zero)
			{
				Marshal.Release(value);
			}
		}
		_queuePtrs.Clear();
		_active.Clear();
		_pool.Clear();
	}

	nint IParameterChanges.AddParameterData(in uint id, out int index)
	{
		return AddParameterData(in id, out index);
	}
}
