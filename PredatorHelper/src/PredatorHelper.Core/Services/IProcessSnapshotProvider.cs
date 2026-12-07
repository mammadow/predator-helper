namespace PredatorHelper.Core.Services;

public interface IProcessSnapshotProvider
{
    IReadOnlySet<string> GetRunningProcessNames();
}
