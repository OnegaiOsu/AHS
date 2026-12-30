namespace HSAssist.Core.Models;

/// <summary>Who made a model, where it came from and under which terms.</summary>
public sealed record ModelInfo(string Id, string Name, string License, string Source);

/// <summary>
/// The root of every model in HSAssist. Each kind of model (stem separator, beat tracker,
/// drum transcriber) extends this with one task-specific method, so models of the same kind
/// are interchangeable and can be swapped or combined from configuration.
/// </summary>
public interface IModel : IDisposable
{
    ModelInfo Info { get; }
}
