using CommunityToolkit.Mvvm.Input;
using RhythmPads.Models;

namespace RhythmPads.PageModels
{
    public interface IProjectTaskPageModel
    {
        IAsyncRelayCommand<ProjectTask> NavigateToTaskCommand { get; }
        bool IsBusy { get; }
    }
}