using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace ICorDebugSharp;

/// <summary>
/// The <see cref="StrategyBasedComWrappers"/> that every generated interface is marshalled with.
/// </summary>
/// <remarks>
/// The runtime's default strategy reads an interface's <c>IUnknownDerivedAttribute</c> with reflection on every lookup, and a COM object
/// looks an interface up the first time it is cast to it (a failed cast, e.g. <c>value is ICorDebugBoxValue</c>, looks it up every time).
/// ICorDebug hands out a new COM object for nearly every call, so that reflection was most of the cost of a call. Here each interface's details
/// are looked up once, then cached.
/// </remarks>
public sealed class CachingComWrappers : StrategyBasedComWrappers
{
	/// <summary>The instance the generated marshallers use.</summary>
	public static CachingComWrappers Instance { get; } = new();

	internal IIUnknownInterfaceDetailsStrategy InterfaceDetailsStrategy { get; }

	private CachingComWrappers()
	{
		InterfaceDetailsStrategy = new CachingInterfaceDetailsStrategy(base.GetOrCreateInterfaceDetailsStrategy());
	}

	/// <inheritdoc />
	protected override IIUnknownInterfaceDetailsStrategy GetOrCreateInterfaceDetailsStrategy() => InterfaceDetailsStrategy;

	private sealed class CachingInterfaceDetailsStrategy(IIUnknownInterfaceDetailsStrategy inner) : IIUnknownInterfaceDetailsStrategy
	{
		// Null is cached too: a type that is not a COM interface (e.g. a cast to IDisposable) stays not one
		private readonly ConcurrentDictionary<RuntimeTypeHandle, IIUnknownDerivedDetails?> _derivedDetails = new();
		private readonly ConcurrentDictionary<RuntimeTypeHandle, IComExposedDetails?> _exposedDetails = new();

		public IIUnknownDerivedDetails? GetIUnknownDerivedDetails(RuntimeTypeHandle type) =>
			_derivedDetails.TryGetValue(type, out var details) ? details : _derivedDetails.GetOrAdd(type, inner.GetIUnknownDerivedDetails(type));

		public IComExposedDetails? GetComExposedTypeDetails(RuntimeTypeHandle type) =>
			_exposedDetails.TryGetValue(type, out var details) ? details : _exposedDetails.GetOrAdd(type, inner.GetComExposedTypeDetails(type));
	}
}

/// <summary>
/// <see cref="ComInterfaceMarshaller{T}"/>, using <see cref="CachingComWrappers"/> instead of the runtime's default instance.
/// </summary>
/// <typeparam name="T">The managed type that represents a COM interface type</typeparam>
[CustomMarshaller(typeof(CustomMarshallerAttribute.GenericPlaceholder), MarshalMode.Default, typeof(CachingComInterfaceMarshaller<>))]
public static unsafe class CachingComInterfaceMarshaller<T>
{
	private static readonly Guid? TargetInterfaceIid = CachingComWrappers.Instance.InterfaceDetailsStrategy.GetIUnknownDerivedDetails(typeof(T).TypeHandle)?.Iid;

	/// <summary>Converts a managed object to a COM interface pointer for the COM interface represented by <typeparamref name="T"/>.</summary>
	public static void* ConvertToUnmanaged(T? managed)
	{
		if (managed is null) return null;
		if (ComWrappers.TryGetComInstance(managed, out var unknown) is false)
		{
			unknown = CachingComWrappers.Instance.GetOrCreateComInterfaceForObject(managed, CreateComInterfaceFlags.None);
		}
		return CastIUnknownToInterfaceType(unknown);
	}

	/// <summary>Converts a COM interface pointer to a managed object.</summary>
	public static T? ConvertToManaged(void* unmanaged)
	{
		if (unmanaged is null) return default;
		return (T)CachingComWrappers.Instance.GetOrCreateObjectForComInstance((nint)unmanaged, CreateObjectFlags.Unwrap);
	}

	/// <summary>Releases a reference to the COM interface pointer.</summary>
	public static void Free(void* unmanaged)
	{
		if (unmanaged is not null) Marshal.Release((nint)unmanaged);
	}

	internal static void* CastIUnknownToInterfaceType(nint unknown)
	{
		if (TargetInterfaceIid is not { } iid) return (void*)unknown;
		var hr = Marshal.QueryInterface(unknown, in iid, out var ppv);
		Marshal.Release(unknown);
		if (hr is not 0) throw new InvalidCastException($"Unable to cast the provided managed object to a COM interface with ID '{iid:B}'");
		return (void*)ppv;
	}
}
