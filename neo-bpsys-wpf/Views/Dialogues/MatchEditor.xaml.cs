using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

namespace neo_bpsys_wpf.Views.Dialogues
{
    /// <summary>
    /// MatchEditor.xaml 的交互逻辑
    /// </summary>
    public partial class MatchEditor : UserControl
    {
        public MatchEditor(ObservableCollection<Team> teams)
        {
            InitializeComponent();
            TeamList = teams;
            DataContext = this;
        }

        public ObservableCollection<Team> TeamList { get; }

        public List<MatchFormat> MatchFormatList { get; } = [.. Enum.GetValues<MatchFormat>()];


        public Team? HomeTeam
        {
            get { return (Team?)GetValue(HomeTeamProperty); }
            set { SetValue(HomeTeamProperty, value); }
        }

        // Using a DependencyProperty as the backing store for HomeTeam.  This enables animation, styling, binding, etc...
        public static readonly DependencyProperty HomeTeamProperty =
            DependencyProperty.Register(nameof(HomeTeam), typeof(Team), typeof(MatchEditor),
                new PropertyMetadata(null));


        public Team? AwayTeam
        {
            get { return (Team?)GetValue(AwayTeamProperty); }
            set { SetValue(AwayTeamProperty, value); }
        }

        // Using a DependencyProperty as the backing store for AwayTeam.  This enables animation, styling, binding, etc...
        public static readonly DependencyProperty AwayTeamProperty =
            DependencyProperty.Register(nameof(AwayTeam), typeof(Team), typeof(MatchEditor),
                new PropertyMetadata(null));

        private static readonly DependencyPropertyKey CanSavePropertyKey =
            DependencyProperty.RegisterReadOnly(nameof(CanSave), typeof(bool), typeof(MatchEditor),
                new PropertyMetadata(false));

        public static readonly DependencyProperty CanSaveProperty =
            CanSavePropertyKey.DependencyProperty;

        public bool CanSave => (bool)GetValue(CanSaveProperty);

        public DateTime StartTime { get; set; } = DateTime.Now;

        public MatchFormat SelectedFormat { get; set; } = MatchFormat.Bo5;

        private static void OnTeamChanged(
            DependencyObject d,
            DependencyPropertyChangedEventArgs e)
        {
            var editor = (MatchEditor)d;

            editor.SetValue(
                CanSavePropertyKey,
                editor.HomeTeam is not null
                && editor.AwayTeam is not null);
        }
    }
}