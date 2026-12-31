using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Force.DeepCloner;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.Views.Dialogues;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Data;
using Wpf.Ui.Controls;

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

    public ObservableCollection<MatchViewModel> MatchList { get; } = [];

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
        MatchList.Add(matchVm);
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

        if (result == ContentDialogResult.Primary)
            MatchList.Remove(matchViewModel);
    }

    [RelayCommand]
    private async Task CreateMatch()
    {
        var match = new Match();
        var editor = new MatchEditor(_sharedDataService.TeamList)
        {
            StartTime = match.StartTime
        };
        ContentDialog dialog = new()
        {
            Title = "新建队伍",
            Content = editor,
            PrimaryButtonText = "保存",
            PrimaryButtonIcon = new SymbolIcon(SymbolRegular.Save24),
            CloseButtonText = "取消",
            CloseButtonIcon = new SymbolIcon(SymbolRegular.Dismiss24)
        };

        dialog.Opened += (_, _) =>
        {
            if (dialog.Template.FindName("PrimaryButton", dialog)
                is System.Windows.Controls.Button button)
            {
                button.SetBinding(
                    UIElement.IsEnabledProperty,
                    new Binding(nameof(MatchEditor.CanSave))
                    {
                        Source = editor,
                        Mode = BindingMode.OneWay
                    });
            }
        };

        var result = await _contentDialogService.ShowAsync(dialog);

        if (result == ContentDialogResult.Primary)
        {
            match.StartTime = editor.StartTime;
            match.HomeTeam.ChangeTeam(editor.HomeTeam!);
            match.AwayTeam.ChangeTeam(editor.AwayTeam!);
            match.MatchFormat = editor.SelectedFormat;
            MatchList.Add(new MatchViewModel(match));
        }
    }
    
    [RelayCommand]
    private async Task EditMatch(MatchViewModel matchViewModel)
    {
        await ShowMatchEditorAsync(matchViewModel.ThisMatch);
    }

    private async Task ShowMatchEditorAsync(Match? match = null)
    {
        var editor = new MatchEditor(_sharedDataService.TeamList);
        editor.StartTime = match?.StartTime ?? DateTime.Now;
        ContentDialog dialog = new()
        {
            Title = match is null ? "新建比赛" : "编辑比赛",
            Content = editor,
            PrimaryButtonText = "保存",
            PrimaryButtonIcon = new SymbolIcon(SymbolRegular.Save24),
            CloseButtonText = "取消",
            CloseButtonIcon = new SymbolIcon(SymbolRegular.Dismiss24)
        };

        var result = await _contentDialogService.ShowAsync(dialog);

        if (result != ContentDialogResult.Primary)
            return;

        if(match is not null)
        {
            match.StartTime = editor.StartTime;
            match.HomeTeam.ChangeTeam(editor.HomeTeam!);
            match.AwayTeam.ChangeTeam(editor.AwayTeam!);
            match.MatchFormat = editor.SelectedFormat;
            return;
        }

        var newMatch = new Match
        {
            StartTime = editor.StartTime,
            MatchFormat = editor.SelectedFormat
        };
        newMatch.HomeTeam.ChangeTeam(editor.HomeTeam!);
        newMatch.AwayTeam.ChangeTeam(editor.AwayTeam!);
        MatchList.Add(new MatchViewModel(newMatch));
    }

    public partial class MatchViewModel : ViewModelBase
    {
        public MatchViewModel(Match thisMatch)
        {
            ThisMatch = thisMatch;
        }

        public Match ThisMatch { get; set; }

        [ObservableProperty] public partial bool IsMatchEnabled { get; set; }
    }
}