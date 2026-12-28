using System.Threading.Tasks;
using System.Windows.Controls;
using Assistant.Services;

namespace Assistant;

public partial class GithubProgramsPanel : UserControl
{
    public GithubProgramsPanel()
    {
        InitializeComponent();
    }

    public Task LoadAsync(AuthSession session) => Task.CompletedTask;
}
