namespace HSAssist.Tests;

/// <summary>Tests that run while no other does: they look at what the app keeps for a few files only, or at how long something takes.</summary>
[CollectionDefinition("Alone", DisableParallelization = true)]
public sealed class Alone;
