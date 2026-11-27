
namespace ICorDebugSharp.Extensions;

public static class CorDebugModuleManualExtensions
{
	public static T GetMetaDataInterface<T>(this ICorDebugModule module) where T : class
	{
		var result = TryGetMetaDataInterface(module, out T? metadata);
		if (result < 0 || metadata is null)
		{
			throw new InvalidOperationException($"Failed to get metadata interface of type {typeof(T).FullName} from module {module.Name}. HRESULT: 0x{result:X8}");
		}
		return metadata;
	}

	public static int TryGetMetaDataInterface<T>(this ICorDebugModule module, out T? metadata) where T : class
	{
		var iid = Iid<T>.Value;
		var hr = module.TryGetMetaDataInterface(ref iid, out var value);

		metadata = hr >= 0 ? (T?)value : null;
		return hr;
	}

	/// <summary>
	/// The IID of <typeparamref name="T"/>, from its <c>[Guid]</c> attribute, looked up once per type.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="Type.GUID"/> reads the attribute from the type's metadata on every call (about 200 ns),
	/// where reading this field takes a few.
	/// </para>
	/// <para>
	/// This works as a cache because static fields belong to each constructed generic type, not to the generic
	/// definition: <c>Iid&lt;IMetaDataImport&gt;</c> and <c>Iid&lt;IMetaDataImport2&gt;</c> are different types,
	/// each with its own <see cref="Value"/>. The first time code touches <c>Iid&lt;X&gt;</c>, the runtime creates
	/// that type's statics and runs its initialiser, so <c>typeof(X).GUID</c> is evaluated then, once, for that X.
	/// The runtime makes sure only one thread runs it, and that no thread reads <see cref="Value"/> before it is set.
	/// Every later read of <c>Iid&lt;X&gt;.Value</c> is a plain field load, so no dictionary or lock is needed.
	/// </para>
	/// </remarks>
	private static class Iid<T>
	{
		public static readonly Guid Value = typeof(T).GUID;
	}
}
