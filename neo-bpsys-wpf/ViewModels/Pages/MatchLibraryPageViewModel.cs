using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using Force.DeepCloner;
using neo_bpsys_wpf.Services;
using Wpf.Ui.Controls;
using neo_bpsys_wpf.Views.Dialogues;

namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class MatchLibraryPageViewModel : ViewModelBase
{
    private readonly ISharedDataService _sharedDataService;
    private readonly IContentDialogService _contentDialogService;

    public MatchLibraryPageViewModel(ISharedDataService sharedDataService, IContentDialogService contentDialogService)
    {
        _sharedDataService = sharedDataService;
        _contentDialogService = contentDialogService;
        
    }

    public ObservableCollection<MatchViewModel> Matches { get; } = [];

    [RelayCommand]
    private void SwitchMatch(MatchViewModel matchViewModel)
    {
        _sharedDataService.CurrentMatch = matchViewModel.ThisMatch;
    }

    [RelayCommand]
    private void DuplicateMatch(Match match)
    {
        var newMatch = match.DeepClone();
        var matchVm = new MatchViewModel(newMatch);
        Matches.Add(matchVm);
    }

    [RelayCommand]
    private async Task DeleteMatch(MatchViewModel matchViewModel)
    {
        var result = await _contentDialogService.ShowAsync(new ContentDialog
        {
            Title = "删除确认",
            Content = "是否删除本场赛事",
            PrimaryButtonText = "删除",
            PrimaryButtonIcon = new SymbolIcon(SymbolRegular.Delete24),
            CloseButtonText = "取消",
            CloseButtonIcon = new SymbolIcon(SymbolRegular.Dismiss24),
        });
        
        if(result == ContentDialogResult.Primary)
            Matches.Remove(matchViewModel);
    }

    [RelayCommand]
    private async Task CreateMatch()
    {
        var match = new Match();
        var editor = new MatchEditor(_sharedDataService.TeamList);
        editor.StartTime = match.StartTime;
        var result = await _contentDialogService.ShowAsync(new ContentDialog
        {
            Title = "新建队伍",
            Content = editor,
            PrimaryButtonText = "保存",
            PrimaryButtonIcon = new SymbolIcon(SymbolRegular.Save24),
            CloseButtonText = "取消",
            CloseButtonIcon = new SymbolIcon(SymbolRegular.Dismiss24)
        });

        if(result == ContentDialogResult.Primary)
        {
            match.StartTime = editor.StartTime;
            match.HomeTeam.ChangeTeam(editor.HomeTeam);
        }
    }

    public partial class MatchViewModel : ViewModelBase
    {
        public MatchViewModel(Match thisMatch)
        {
            ThisMatch = thisMatch;
        }
        public Match ThisMatch { get; set; }

        [ObservableProperty]
        public partial bool IsMatchEnabled { get; set; }

        [RelayCommand]
        private void EditMatch()
        {
            // TODO: Edit match
        }
    }
}
