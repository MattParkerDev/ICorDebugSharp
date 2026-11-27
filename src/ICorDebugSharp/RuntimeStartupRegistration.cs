using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ICorDebugSharp;

public static unsafe partial class DbgShim
{
	/// <summary>
	/// Registers for the runtime in <paramref name="processId"/> starting, returning once dbgshim is listening for it.
	/// <see cref="RuntimeStartupRegistration.CorDebug"/> completes with the <see cref="ICorDebug"/> for that runtime, and the runtime is held
	/// at its startup notification until <see cref="RuntimeStartupRegistration.ContinueStartup"/> is called or the registration is disposed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Attach (<see cref="ICorDebug.TryInitialize"/>, <see cref="ICorDebug.TrySetManagedHandler"/>, <see cref="ICorDebug.TryDebugActiveProcess"/>)
	/// before continuing. The runtime has not run any user code yet, so the debugger sees every module load and can bind breakpoints before
	/// any code in them runs. Continuing first makes this an attach to a running process: on Windows the runtime carries on unattached, and
	/// code that runs before the attach completes, such as the start of <c>Main</c>, is missed.
	/// </para>
	/// <para>
	/// A process started with <c>DOTNET_DefaultDiagnosticPortSuspend</c> must only be resumed after this returns. If the runtime gets past
	/// its startup notification while dbgshim is still registering, dbgshim can wait for a startup event that is never signalled.
	/// </para>
	/// <para>The registration must be disposed, whether or not the runtime started. Until then a started runtime stays held.</para>
	/// </remarks>
	/// <param name="processId">The process to wait for the runtime in</param>
	/// <param name="applicationGroupId">The macOS application group ID of a sandboxed process, otherwise null</param>
	public static RuntimeStartupRegistration RegisterForRuntimeStartup(uint processId, string? applicationGroupId = null) =>
		RuntimeStartupRegistration.Register(processId, applicationGroupId);
}

/// <summary>
/// A registration with dbgshim for the runtime in a process starting, from <see cref="DbgShim.RegisterForRuntimeStartup(uint, string?)"/>.
/// Disposing it lets a held runtime continue, unregisters, and cancels <see cref="CorDebug"/> if the runtime has not started yet.
/// </summary>
public sealed unsafe class RuntimeStartupRegistration : IDisposable
{
	// The registrations whose callback has not run yet, keyed by the parameter dbgshim passes back to the callback.
	// dbgshim is given a key rather than a GCHandle, because a callback can run after Dispose: UnregisterForRuntimeStartup
	// gives up waiting for the callback thread after 60 seconds, and does not wait at all when called on that thread.
	// A late callback then finds nothing, rather than a freed handle.
	private static readonly ConcurrentDictionary<nint, RuntimeStartupRegistration> Pending = new();
	private static long _lastKey;

	private readonly nint _key;
	private readonly uint _processId;
	// RunContinuationsAsynchronously, so code awaiting CorDebug never runs on dbgshim's callback thread, which is held until ContinueStartup
	private readonly TaskCompletionSource<ICorDebug> _corDebug = new(TaskCreationOptions.RunContinuationsAsynchronously);
	// Set by ContinueStartup and Dispose. Never disposed, so setting it can never race with disposing it
	private readonly ManualResetEventSlim _continueStartup = new(false);
	private nint _unregisterToken;
	private int _disposed;

	private RuntimeStartupRegistration(nint key, uint processId)
	{
		_key = key;
		_processId = processId;
	}

	/// <summary>
	/// Completes with the runtime's <see cref="ICorDebug"/> once it starts, faults with a <see cref="COMException"/> if dbgshim could not create it,
	/// and is cancelled if the registration is disposed first. The runtime is held until <see cref="ContinueStartup"/>.
	/// </summary>
	public Task<ICorDebug> CorDebug => _corDebug.Task;

	internal static RuntimeStartupRegistration Register(uint processId, string? applicationGroupId)
	{
		var registration = new RuntimeStartupRegistration((nint)Interlocked.Increment(ref _lastKey), processId);
		// Added before registering, as dbgshim can call back on its own thread before RegisterForRuntimeStartupEx returns
		Pending[registration._key] = registration;
		int hr;
		nint unregisterToken;
		try
		{
			hr = DbgShim.RegisterForRuntimeStartupEx(processId, applicationGroupId, &OnRuntimeStartup, registration._key, out unregisterToken);
		}
		catch
		{
			Pending.TryRemove(registration._key, out _);
			throw;
		}
		if (hr < 0)
		{
			Pending.TryRemove(registration._key, out _);
			// dbgshim releases its helper itself when registering fails, so there is nothing to unregister
			Marshal.ThrowExceptionForHR(hr);
		}
		registration._unregisterToken = unregisterToken;
		return registration;
	}

	/// <summary>
	/// Lets the runtime continue from its startup notification, once the debugger has attached. Safe to call more than once, from any thread,
	/// and before the runtime has started, in which case the runtime is not held at all.
	/// </summary>
	public void ContinueStartup() => _continueStartup.Set();

	/// <summary>
	/// Lets a held runtime continue, and unregisters from dbgshim, waiting for its callback thread to finish. Safe to call more than once,
	/// and from any thread.
	/// </summary>
	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) is 1) return;
		// First, as unregistering waits for the callback thread, which is held until this is set
		_continueStartup.Set();
		if (_unregisterToken is not 0) DbgShim.UnregisterForRuntimeStartup(_unregisterToken);
		// After unregistering, so a callback that was already running has finished, and one that comes later finds nothing
		if (Pending.TryRemove(_key, out _)) _corDebug.TrySetCanceled();
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnRuntimeStartup(void* pCordb, void* parameter, int hr)
	{
		// dbgshim calls back at most once per registration with a result. On success its reference to pCordb becomes the callback's to release.
		// The runtime waits at its startup notification until this returns. Nothing may be thrown back into dbgshim.
		if (Pending.TryRemove((nint)parameter, out var registration) is false)
		{
			// Disposed before the runtime started
			if (pCordb is not null) Marshal.Release((nint)pCordb);
			return;
		}
		if (pCordb is null)
		{
			var error = hr < 0 ? hr : unchecked((int)0x80004005); // E_FAIL, if dbgshim gave no error
			registration._corDebug.TrySetException(new COMException($"dbgshim could not create the debugging interface for the runtime in process {registration._processId}", error));
			return;
		}
		try
		{
			var corDebug = CachingComInterfaceMarshaller<ICorDebug>.ConvertToManaged(pCordb)!;
			registration._corDebug.TrySetResult(corDebug);
		}
		catch (Exception ex)
		{
			registration._corDebug.TrySetException(ex);
			return;
		}
		finally
		{
			// The wrapper holds its own reference
			Marshal.Release((nint)pCordb);
		}
		// Hold the runtime until the debugger has attached
		registration._continueStartup.Wait();
	}
}
