using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace NAudio.Vst3;

/// <summary>
/// Read-only collection of every parameter exposed by a <see cref="T:NAudio.Vst3.Vst3Plugin" />'s
/// <c>IEditController</c>, in declaration order.
/// </summary>
/// <remarks>
/// <para>
/// Built once at plug-in instantiation by walking <c>IEditController::getParameterCount</c> /
/// <c>getParameterInfo</c>. The collection itself is immutable; individual
/// <see cref="T:NAudio.Vst3.Vst3Parameter" /> values are live (each property read round-trips to the
/// controller).
/// </para>
/// </remarks>
public sealed class Vst3ParameterCollection : IReadOnlyList<Vst3Parameter>, IEnumerable<Vst3Parameter>, IEnumerable, IReadOnlyCollection<Vst3Parameter>
{
	private readonly List<Vst3Parameter> _ordered;

	private readonly Dictionary<uint, Vst3Parameter> _byId;

	/// <inheritdoc />
	public int Count => _ordered.Count;

	/// <inheritdoc />
	public Vst3Parameter this[int index] => _ordered[index];

	/// <summary>
	/// The bypass parameter, if the plug-in declared one with
	/// <see cref="F:NAudio.Vst3.Vst3ParameterFlags.IsBypass" />. Most hosts surface bypass as a switch separate
	/// from the rest of the parameter list.
	/// </summary>
	public Vst3Parameter? BypassParameter { get; }

	internal Vst3ParameterCollection(IList<Vst3Parameter> parameters)
	{
		_ordered = new List<Vst3Parameter>(parameters);
		_byId = new Dictionary<uint, Vst3Parameter>(_ordered.Count);
		foreach (Vst3Parameter item in _ordered)
		{
			_byId.TryAdd(item.Id, item);
		}
		BypassParameter = _ordered.FirstOrDefault((Vst3Parameter p) => p.IsBypass);
	}

	/// <summary>O(1) lookup by VST 3 parameter id.</summary>
	/// <exception cref="T:System.Collections.Generic.KeyNotFoundException">When no parameter has the requested id.</exception>
	public Vst3Parameter GetById(uint id)
	{
		return _byId[id];
	}

	/// <summary>Tries to find a parameter by id without throwing.</summary>
	public bool TryGetById(uint id, out Vst3Parameter parameter)
	{
		return _byId.TryGetValue(id, out parameter);
	}

	/// <summary>
	/// Case-insensitive title lookup; returns <c>null</c> when no match is found. Titles are
	/// NOT guaranteed unique across a plug-in — for unambiguous addressing prefer
	/// <see cref="M:NAudio.Vst3.Vst3ParameterCollection.GetById(System.UInt32)" />.
	/// </summary>
	public Vst3Parameter? FindByTitle(string title)
	{
		ArgumentNullException.ThrowIfNull(title, "title");
		foreach (Vst3Parameter item in _ordered)
		{
			if (string.Equals(item.Title, title, StringComparison.OrdinalIgnoreCase))
			{
				return item;
			}
		}
		return null;
	}

	/// <inheritdoc />
	public IEnumerator<Vst3Parameter> GetEnumerator()
	{
		return _ordered.GetEnumerator();
	}

	IEnumerator IEnumerable.GetEnumerator()
	{
		return GetEnumerator();
	}
}
