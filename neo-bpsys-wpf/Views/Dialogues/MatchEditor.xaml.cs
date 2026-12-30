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

        public Team? HomeTeam { get; set; }

        public Team? AwayTeam { get; set; }

        public DateTime StartTime { get; set; } = DateTime.Now;

        public MatchFormat SelectedFormat { get; set; } = MatchFormat.Bo5;
    }
}
