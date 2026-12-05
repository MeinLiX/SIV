namespace SIV.Application.Interfaces;

/// <summary>
/// Manages secondary storage unit (casket) windows, deduplicating open windows by casket ID.
/// </summary>
public interface ICasketWindowService
{
    bool TryActivateExisting(ulong casketId);
    void OpenCasketWindow(ulong casketId, object viewModel);
    void CloseAll();
}
