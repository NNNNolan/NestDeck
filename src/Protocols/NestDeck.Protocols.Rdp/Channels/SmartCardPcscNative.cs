using System.Runtime.InteropServices;

namespace NestDeck.Protocols.Rdp.Channels;

// Separate declarations preserve Win32 LLP64, pcsc-lite LP64 and Apple fixed-width handles.
internal static unsafe partial class SmartCardPcscNative
{
    internal static partial class Windows
    {
        [LibraryImport("winscard.dll", EntryPoint = "SCardEstablishContext")]
        internal static partial uint EstablishContext(uint scope, nint reserved1, nint reserved2, nint* context);
        [LibraryImport("winscard.dll", EntryPoint = "SCardReleaseContext")]
        internal static partial uint ReleaseContext(nint context);
        [LibraryImport("winscard.dll", EntryPoint = "SCardIsValidContext")]
        internal static partial uint IsValidContext(nint context);
        [LibraryImport("winscard.dll", EntryPoint = "SCardCancel")]
        internal static partial uint Cancel(nint context);
        [LibraryImport("winscard.dll", EntryPoint = "SCardListReadersW")]
        internal static partial uint ListReaders(nint context, byte* groups, byte* readers, uint* length);
        [LibraryImport("winscard.dll", EntryPoint = "SCardListReaderGroupsW")]
        internal static partial uint ListReaderGroups(nint context, byte* groups, uint* length);
        [LibraryImport("winscard.dll", EntryPoint = "SCardGetStatusChangeW")]
        internal static partial uint GetStatusChange(nint context, uint timeout, byte* readers, uint count);
        [LibraryImport("winscard.dll", EntryPoint = "SCardConnectW")]
        internal static partial uint Connect(nint context, byte* reader, uint shareMode, uint protocols, nint* card, uint* activeProtocol);
        [LibraryImport("winscard.dll", EntryPoint = "SCardReconnect")]
        internal static partial uint Reconnect(nint card, uint shareMode, uint protocols, uint initialization, uint* activeProtocol);
        [LibraryImport("winscard.dll", EntryPoint = "SCardDisconnect")]
        internal static partial uint Disconnect(nint card, uint disposition);
        [LibraryImport("winscard.dll", EntryPoint = "SCardBeginTransaction")]
        internal static partial uint BeginTransaction(nint card);
        [LibraryImport("winscard.dll", EntryPoint = "SCardEndTransaction")]
        internal static partial uint EndTransaction(nint card, uint disposition);
        [LibraryImport("winscard.dll", EntryPoint = "SCardStatusW")]
        internal static partial uint Status(nint card, byte* readers, uint* readerLength, uint* state, uint* protocol, byte* atr, uint* atrLength);
        [LibraryImport("winscard.dll", EntryPoint = "SCardTransmit")]
        internal static partial uint Transmit(nint card, byte* sendPci, byte* send, uint sendLength, byte* receivePci, byte* receive, uint* receiveLength);
        [LibraryImport("winscard.dll", EntryPoint = "SCardControl")]
        internal static partial uint Control(nint card, uint code, byte* input, uint inputLength, byte* output, uint outputLength, uint* returned);
        [LibraryImport("winscard.dll", EntryPoint = "SCardGetAttrib")]
        internal static partial uint GetAttrib(nint card, uint attribute, byte* output, uint* length);
        [LibraryImport("winscard.dll", EntryPoint = "SCardSetAttrib")]
        internal static partial uint SetAttrib(nint card, uint attribute, byte* value, uint length);
    }
    internal static partial class Linux
    {
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardEstablishContext")]
        internal static partial nint EstablishContext(nuint scope, nint reserved1, nint reserved2, nint* context);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardReleaseContext")]
        internal static partial nint ReleaseContext(nint context);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardIsValidContext")]
        internal static partial nint IsValidContext(nint context);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardCancel")]
        internal static partial nint Cancel(nint context);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardListReaders")]
        internal static partial nint ListReaders(nint context, byte* groups, byte* readers, nuint* length);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardListReaderGroups")]
        internal static partial nint ListReaderGroups(nint context, byte* groups, nuint* length);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardGetStatusChange")]
        internal static partial nint GetStatusChange(nint context, nuint timeout, byte* readers, nuint count);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardConnect")]
        internal static partial nint Connect(nint context, byte* reader, nuint shareMode, nuint protocols, nint* card, nuint* activeProtocol);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardReconnect")]
        internal static partial nint Reconnect(nint card, nuint shareMode, nuint protocols, nuint initialization, nuint* activeProtocol);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardDisconnect")]
        internal static partial nint Disconnect(nint card, nuint disposition);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardBeginTransaction")]
        internal static partial nint BeginTransaction(nint card);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardEndTransaction")]
        internal static partial nint EndTransaction(nint card, nuint disposition);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardStatus")]
        internal static partial nint Status(nint card, byte* readers, nuint* readerLength, nuint* state, nuint* protocol, byte* atr, nuint* atrLength);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardTransmit")]
        internal static partial nint Transmit(nint card, byte* sendPci, byte* send, nuint sendLength, byte* receivePci, byte* receive, nuint* receiveLength);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardControl")]
        internal static partial nint Control(nint card, nuint code, byte* input, nuint inputLength, byte* output, nuint outputLength, nuint* returned);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardGetAttrib")]
        internal static partial nint GetAttrib(nint card, nuint attribute, byte* output, nuint* length);
        [LibraryImport("libpcsclite.so.1", EntryPoint = "SCardSetAttrib")]
        internal static partial nint SetAttrib(nint card, nuint attribute, byte* value, nuint length);
    }
    // Loaded via NativeLibrary so .NET for iOS does not emit -framework PCSC from a PE ModuleRef.
    internal static class Mac
    {
        private const string Library = "/System/Library/Frameworks/PCSC.framework/PCSC";
        private static Exports? _exports;
        private static Exports Api => Volatile.Read(ref _exports) ?? Load();

        internal static uint EstablishContext(uint scope, nint reserved1, nint reserved2, int* context) =>
            Api.EstablishContext(scope, reserved1, reserved2, context);
        internal static uint ReleaseContext(int context) => Api.ReleaseContext(context);
        internal static uint IsValidContext(int context) => Api.IsValidContext(context);
        internal static uint Cancel(int context) => Api.Cancel(context);
        internal static uint ListReaders(int context, byte* groups, byte* readers, uint* length) =>
            Api.ListReaders(context, groups, readers, length);
        internal static uint ListReaderGroups(int context, byte* groups, uint* length) =>
            Api.ListReaderGroups(context, groups, length);
        internal static uint GetStatusChange(int context, uint timeout, byte* readers, uint count) =>
            Api.GetStatusChange(context, timeout, readers, count);
        internal static uint Connect(int context, byte* reader, uint shareMode, uint protocols, int* card, uint* activeProtocol) =>
            Api.Connect(context, reader, shareMode, protocols, card, activeProtocol);
        internal static uint Reconnect(int card, uint shareMode, uint protocols, uint initialization, uint* activeProtocol) =>
            Api.Reconnect(card, shareMode, protocols, initialization, activeProtocol);
        internal static uint Disconnect(int card, uint disposition) => Api.Disconnect(card, disposition);
        internal static uint BeginTransaction(int card) => Api.BeginTransaction(card);
        internal static uint EndTransaction(int card, uint disposition) => Api.EndTransaction(card, disposition);
        internal static uint Status(int card, byte* readers, uint* readerLength, uint* state, uint* protocol, byte* atr, uint* atrLength) =>
            Api.Status(card, readers, readerLength, state, protocol, atr, atrLength);
        internal static uint Transmit(int card, byte* sendPci, byte* send, uint sendLength, byte* receivePci, byte* receive, uint* receiveLength) =>
            Api.Transmit(card, sendPci, send, sendLength, receivePci, receive, receiveLength);
        internal static uint Control(int card, uint code, byte* input, uint inputLength, byte* output, uint outputLength, uint* returned) =>
            Api.Control(card, code, input, inputLength, output, outputLength, returned);
        internal static uint GetAttrib(int card, uint attribute, byte* output, uint* length) =>
            Api.GetAttrib(card, attribute, output, length);
        internal static uint SetAttrib(int card, uint attribute, byte* value, uint length) =>
            Api.SetAttrib(card, attribute, value, length);

        private static Exports Load()
        {
            nint handle = NativeLibrary.Load(Library);
            try
            {
                var loaded = new Exports(handle);
                if (Interlocked.CompareExchange(ref _exports, loaded, null) is { } existing)
                {
                    NativeLibrary.Free(handle);
                    return existing;
                }

                return loaded;
            }
            catch
            {
                NativeLibrary.Free(handle);
                throw;
            }
        }

        private sealed class Exports(nint handle)
        {
            internal readonly delegate* unmanaged[Cdecl]<uint, nint, nint, int*, uint> EstablishContext =
                (delegate* unmanaged[Cdecl]<uint, nint, nint, int*, uint>)NativeLibrary.GetExport(handle, "SCardEstablishContext");
            internal readonly delegate* unmanaged[Cdecl]<int, uint> ReleaseContext =
                (delegate* unmanaged[Cdecl]<int, uint>)NativeLibrary.GetExport(handle, "SCardReleaseContext");
            internal readonly delegate* unmanaged[Cdecl]<int, uint> IsValidContext =
                (delegate* unmanaged[Cdecl]<int, uint>)NativeLibrary.GetExport(handle, "SCardIsValidContext");
            internal readonly delegate* unmanaged[Cdecl]<int, uint> Cancel =
                (delegate* unmanaged[Cdecl]<int, uint>)NativeLibrary.GetExport(handle, "SCardCancel");
            internal readonly delegate* unmanaged[Cdecl]<int, byte*, byte*, uint*, uint> ListReaders =
                (delegate* unmanaged[Cdecl]<int, byte*, byte*, uint*, uint>)NativeLibrary.GetExport(handle, "SCardListReaders");
            internal readonly delegate* unmanaged[Cdecl]<int, byte*, uint*, uint> ListReaderGroups =
                (delegate* unmanaged[Cdecl]<int, byte*, uint*, uint>)NativeLibrary.GetExport(handle, "SCardListReaderGroups");
            internal readonly delegate* unmanaged[Cdecl]<int, uint, byte*, uint, uint> GetStatusChange =
                (delegate* unmanaged[Cdecl]<int, uint, byte*, uint, uint>)NativeLibrary.GetExport(handle, "SCardGetStatusChange");
            internal readonly delegate* unmanaged[Cdecl]<int, byte*, uint, uint, int*, uint*, uint> Connect =
                (delegate* unmanaged[Cdecl]<int, byte*, uint, uint, int*, uint*, uint>)NativeLibrary.GetExport(handle, "SCardConnect");
            internal readonly delegate* unmanaged[Cdecl]<int, uint, uint, uint, uint*, uint> Reconnect =
                (delegate* unmanaged[Cdecl]<int, uint, uint, uint, uint*, uint>)NativeLibrary.GetExport(handle, "SCardReconnect");
            internal readonly delegate* unmanaged[Cdecl]<int, uint, uint> Disconnect =
                (delegate* unmanaged[Cdecl]<int, uint, uint>)NativeLibrary.GetExport(handle, "SCardDisconnect");
            internal readonly delegate* unmanaged[Cdecl]<int, uint> BeginTransaction =
                (delegate* unmanaged[Cdecl]<int, uint>)NativeLibrary.GetExport(handle, "SCardBeginTransaction");
            internal readonly delegate* unmanaged[Cdecl]<int, uint, uint> EndTransaction =
                (delegate* unmanaged[Cdecl]<int, uint, uint>)NativeLibrary.GetExport(handle, "SCardEndTransaction");
            internal readonly delegate* unmanaged[Cdecl]<int, byte*, uint*, uint*, uint*, byte*, uint*, uint> Status =
                (delegate* unmanaged[Cdecl]<int, byte*, uint*, uint*, uint*, byte*, uint*, uint>)NativeLibrary.GetExport(handle, "SCardStatus");
            internal readonly delegate* unmanaged[Cdecl]<int, byte*, byte*, uint, byte*, byte*, uint*, uint> Transmit =
                (delegate* unmanaged[Cdecl]<int, byte*, byte*, uint, byte*, byte*, uint*, uint>)NativeLibrary.GetExport(handle, "SCardTransmit");
            internal readonly delegate* unmanaged[Cdecl]<int, uint, byte*, uint, byte*, uint, uint*, uint> Control =
                (delegate* unmanaged[Cdecl]<int, uint, byte*, uint, byte*, uint, uint*, uint>)NativeLibrary.GetExport(handle, "SCardControl132");
            internal readonly delegate* unmanaged[Cdecl]<int, uint, byte*, uint*, uint> GetAttrib =
                (delegate* unmanaged[Cdecl]<int, uint, byte*, uint*, uint>)NativeLibrary.GetExport(handle, "SCardGetAttrib");
            internal readonly delegate* unmanaged[Cdecl]<int, uint, byte*, uint, uint> SetAttrib =
                (delegate* unmanaged[Cdecl]<int, uint, byte*, uint, uint>)NativeLibrary.GetExport(handle, "SCardSetAttrib");
        }
    }
}
