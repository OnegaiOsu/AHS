using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NAudio.Vst3.Hosting;
using NAudio.Vst3.Interop;

namespace HSAssist.PluginHost.Tests;

/// <summary>The messages plug-ins get from the host to talk to themselves, called as a plug-in calls them.</summary>
[Collection("messages")]
public sealed unsafe class HostMessagesTests
{
    private const int Ok = 0, NotFound = 1;

    /// <summary>What a plug-in asks the host for.</summary>
    private static nint New(Guid what)
    {
        var application = new Vst3HostApplication();
        Assert.Equal(Ok, application.CreateInstance((nint)(&what), (nint)(&what), out nint made));
        return made;
    }

    private static T Of<T>(nint pointer) where T : class => (T)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);

    private static nint Name(string name) => Marshal.StringToCoTaskMemUTF8(name);

    [Fact]
    public void A_message_and_all_in_it_are_gone_with_its_last_reference()
    {
        int messages = Vst3HostMessage.Alive, lists = Vst3HostAttributeList.Alive;
        nint picture = Name("picture"), text = Name("text");
        var bytes = new byte[6000];
        for (int i = 0; i < 1000; i++)
        {
            nint pointer = New(Vst3StandardInterfaceIds.IMessage);
            var calls = *(void***)pointer;
            ((delegate* unmanaged<nint, nint, void>)calls[4])(pointer, text);
            nint list = ((delegate* unmanaged<nint, nint>)calls[5])(pointer);
            Assert.Equal(list, ((delegate* unmanaged<nint, nint>)calls[5])(pointer));
            var set = (delegate* unmanaged<nint, nint, void*, uint, int>)(*(void***)list)[9];
            fixed (byte* p = bytes) { Assert.Equal(Ok, set(list, picture, p, 6000)); Assert.Equal(Ok, set(list, text, p, 10)); Assert.Equal(Ok, set(list, picture, p, 5000)); }
            Assert.Equal((messages + 1, lists + 1), (Vst3HostMessage.Alive, Vst3HostAttributeList.Alive));
            Marshal.AddRef(pointer);
            Assert.Equal(1, Marshal.Release(pointer));
            Assert.Equal(0, Marshal.Release(pointer));
            Assert.Equal((messages, lists), (Vst3HostMessage.Alive, Vst3HostAttributeList.Alive));
        }
    }

    [Fact]
    public void A_list_someone_keeps_stays_when_its_message_goes()
    {
        nint pointer = New(Vst3StandardInterfaceIds.IMessage);
        var message = Of<IMessage>(pointer);
        nint list = message.GetAttributes();
        Marshal.AddRef(list);
        ((ComObject)(object)message).FinalRelease();
        Marshal.Release(pointer);
        var kept = Of<IAttributeList>(list);
        nint a = Name("a");
        Assert.Equal(Ok, kept.SetInt(a, 5));
        Assert.Equal(Ok, kept.GetInt(a, out long five));
        Assert.Equal(5, five);
        ((ComObject)(object)kept).FinalRelease();
        Assert.Equal(0, Marshal.Release(list));
    }

    [Fact]
    public void A_message_has_the_name_it_was_given()
    {
        nint pointer = New(Vst3StandardInterfaceIds.IMessage);
        var message = Of<IMessage>(pointer);
        Assert.Equal(0, message.GetMessageId());
        foreach (string name in new[] { "Spectrum", "", "a longer name than the first" })
        {
            message.SetMessageId(Name(name));
            Assert.Equal(name, Marshal.PtrToStringUTF8(message.GetMessageId()));
        }
        message.SetMessageId(0);
        Assert.Equal(0, message.GetMessageId());
    }

    [Fact]
    public void Values_come_back_as_they_were_set()
    {
        var list = Of<IAttributeList>(New(Vst3StandardInterfaceIds.IAttributeList));
        nint a = Name("a"), b = Name("b"), ab = Name("ab"), none = Name("");
        Assert.Equal(Ok, list.SetInt(a, long.MinValue));
        Assert.Equal(Ok, list.SetFloat(b, -0.1));
        Assert.Equal(Ok, list.SetInt(ab, 7));
        Assert.Equal(Ok, list.SetInt(none, 8));
        Assert.Equal((Ok, long.MinValue), (list.GetInt(a, out long whole), whole));
        Assert.Equal((Ok, -0.1), (list.GetFloat(b, out double broken), broken));
        Assert.Equal((Ok, 7L), (list.GetInt(ab, out whole), whole));
        Assert.Equal((Ok, 8L), (list.GetInt(none, out whole), whole));
        // Another kind under the same name takes its place.
        Assert.Equal(Ok, list.SetFloat(a, 2.5));
        Assert.Equal(NotFound, list.GetInt(a, out _));
        Assert.Equal((Ok, 2.5), (list.GetFloat(a, out broken), broken));
        Assert.Equal(NotFound, list.GetFloat(Name("c"), out _));
        Assert.True(list.SetInt(0, 1) < 0);
        Assert.Equal(NotFound, list.GetInt(0, out _));
    }

    [Fact]
    public void A_value_that_is_not_there_leaves_the_plugins_own()
    {
        nint pointer = New(Vst3StandardInterfaceIds.IAttributeList);
        long whole = 42;
        double broken = 4.2;
        Assert.Equal(NotFound, ((delegate* unmanaged<nint, nint, long*, int>)(*(void***)pointer)[4])(pointer, Name("none"), &whole));
        Assert.Equal(NotFound, ((delegate* unmanaged<nint, nint, double*, int>)(*(void***)pointer)[6])(pointer, Name("none"), &broken));
        Assert.Equal((42, 4.2), (whole, broken));
        Marshal.Release(pointer);
    }

    [Fact]
    public void Text_is_cut_where_it_does_not_fit()
    {
        var list = Of<IAttributeList>(New(Vst3StandardInterfaceIds.IAttributeList));
        nint a = Name("a");
        Assert.Equal(Ok, list.SetString(a, Marshal.StringToCoTaskMemUni("Größe 12")));
        var room = new char[20];
        string Read(int characters)
        {
            Array.Fill(room, 'x');
            fixed (char* p = room) Assert.Equal(Ok, list.GetString(a, (nint)p, (uint)(characters * 2)));
            return new string(room);
        }
        Assert.Equal("Größe 12" + new string('\0', 7) + "xxxxx", Read(15));
        Assert.Equal("Grö\0" + new string('x', 16), Read(4));
        Assert.Equal("\0" + new string('x', 19), Read(1));
        fixed (char* p = room) Assert.True(list.GetString(a, (nint)p, 1) < 0);
        Assert.Equal(Ok, list.SetString(a, 0));
        Assert.Equal(new string('\0', 20), Read(20));
        Assert.Equal(NotFound, list.GetInt(a, out _));
    }

    [Fact]
    public void Bytes_are_copied_and_may_be_the_ones_already_there()
    {
        var list = Of<IAttributeList>(New(Vst3StandardInterfaceIds.IAttributeList));
        nint a = Name("a");
        byte[] bytes = [1, 2, 3, 4, 5];
        fixed (byte* p = bytes) Assert.Equal(Ok, list.SetBinary(a, (nint)p, 5));
        bytes[0] = 99;
        Assert.Equal(Ok, list.GetBinary(a, out nint data, out uint size));
        Assert.Equal([1, 2, 3, 4, 5], new ReadOnlySpan<byte>((void*)data, (int)size).ToArray());
        Assert.Equal(Ok, list.SetBinary(a, data + 1, 3));
        Assert.Equal(Ok, list.GetBinary(a, out data, out size));
        Assert.Equal([2, 3, 4], new ReadOnlySpan<byte>((void*)data, (int)size).ToArray());
        Assert.Equal(Ok, list.SetBinary(a, 0, 0));
        Assert.Equal((Ok, 0u), (list.GetBinary(a, out data, out size), size));
        Assert.Equal((NotFound, 0u, 0), (list.GetBinary(Name("b"), out data, out size), size, data));
    }

    [Fact]
    public void Only_what_it_is_can_be_asked_for()
    {
        foreach (var what in new[] { Vst3StandardInterfaceIds.IMessage, Vst3StandardInterfaceIds.IAttributeList })
        {
            nint pointer = New(what);
            Guid other = Vst3StandardInterfaceIds.IBStream, itself = what, any = Vst3StandardInterfaceIds.FUnknown;
            Assert.True(Marshal.QueryInterface(pointer, in other, out nint no) < 0);
            Assert.Equal(0, no);
            Assert.Equal((Ok, pointer), (Marshal.QueryInterface(pointer, in itself, out nint same), same));
            Assert.Equal((Ok, pointer), (Marshal.QueryInterface(pointer, in any, out same), same));
            Marshal.Release(pointer);
            Marshal.Release(pointer);
            Assert.Equal(0, Marshal.Release(pointer));
        }
    }
}
