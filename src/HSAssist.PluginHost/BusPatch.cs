using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>
/// Gives a plug-in's extra buses real buffers. NAudio.Vst3 3.3.0 tells the plug-in about every bus
/// (process data's bus counts) but fills in only the main one: an aux bus (a synth's extra outputs,
/// an effect's side-chain input) arrives with no channels and a null buffer pointer. A plug-in that
/// writes its aux outputs or reads its side-chain without checking then crashes in process()
/// (Serum 2: 0xC0000005, VB-DANDY: 0xC0000409). Each such bus gets two channels pointing at shared
/// scratch memory (silence for inputs; outputs are discarded), with room for 32 channel pointers in
/// case a plug-in ignores the channel count.
/// </summary>
internal static unsafe class BusPatch
{
    private const int MaxFrames = 8192, Channels = 32;
    private static readonly nint SilentInput = Allocate(), DiscardOutput = Allocate();
    private static readonly nint InputPointers = Pointers(SilentInput), OutputPointers = Pointers(DiscardOutput);

    private static readonly FieldInfo? InputBus = Field("_inputBus"), OutputBus = Field("_outputBus");
    private static readonly FieldInfo? InputCount = Field("_inputBusCount"), OutputCount = Field("_outputBusCount");

    private static FieldInfo? Field(string name) => typeof(Vst3Plugin).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

    private static nint Allocate() => (nint)NativeMemory.AllocZeroed(MaxFrames * sizeof(float));

    private static nint Pointers(nint buffer)
    {
        var pointers = (nint*)NativeMemory.AllocZeroed((nuint)(Channels * sizeof(nint)));
        for (int i = 0; i < Channels; i++) pointers[i] = buffer;
        return (nint)pointers;
    }

    /// <summary>Patches a freshly created plug-in (before its first process call). Returns how many buses it filled.</summary>
    public static int Apply(Vst3Plugin plugin)
    {
        if (InputBus is null || OutputBus is null || InputCount is null || OutputCount is null || plugin.MaxBlockSize > MaxFrames) return 0;
        int patched = 0;
        patched += Fill((Bus*)Pointer.Unbox(InputBus.GetValue(plugin)!), (int)InputCount.GetValue(plugin)!, InputPointers);
        patched += Fill((Bus*)Pointer.Unbox(OutputBus.GetValue(plugin)!), (int)OutputCount.GetValue(plugin)!, OutputPointers);
        return patched;
    }

    private static int Fill(Bus* buses, int count, nint pointers)
    {
        if (buses is null) return 0;
        int patched = 0;
        for (int i = 1; i < count; i++)
        {
            if (buses[i].ChannelBuffers != 0) continue;
            buses[i].NumChannels = 2;
            buses[i].SilenceFlags = 0;
            buses[i].ChannelBuffers = pointers;
            patched++;
        }
        return patched;
    }

    /// <summary>VST3's AudioBusBuffers, as NAudio.Vst3 lays it out.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Bus
    {
        public int NumChannels;
        public ulong SilenceFlags;
        public nint ChannelBuffers;
    }
}
