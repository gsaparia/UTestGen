using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Win32;
using UTestGen.Engine;
using Index = UTestGen.Engine.Index;

namespace UTestGen;
public partial class MainWindow : Window
{
    Index? index;
    CancellationTokenSource? work;
    Node? selected;
    Output? output;
    TestRunEvidence? testResults;
    string? resultsFile;
    ExecutedCoverage? coverage;
    string? coverageFile;
    bool syncingPicker;
    public MainWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            work?.Cancel();
            if (work == null)
                index?.Dispose();
        };
    }

    async Task Busy(Func<CancellationToken, Task> action)
    {
        if (work != null)
            return;
        using var scope = new CancellationTokenSource();
        work = scope;
        RefreshButtons();
        try
        {
            await action(scope.Token);
        }
        catch (OperationCanceledException)
        {
            Status.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            Status.Text = "Operation failed. See Analysis.";
            Notes.Text = ex.ToString();
            Tabs.SelectedIndex = 2;
        }
        finally
        {
            work = null;
            RefreshButtons();
            if (!IsLoaded)
                index?.Dispose();
        }
    }

    void RefreshButtons()
    {
        bool idle = work == null;
        TargetPicker.IsEnabled = OpenButton.IsEnabled = Explorer.IsEnabled = Suites.IsEnabled = MissingOnly.IsEnabled = idle;
        CancelButton.IsEnabled = !idle;
        Progress.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        Progress.IsIndeterminate = !idle;
        ExportProject.IsEnabled = idle && selected?.Targets.Count > 0;
        GenerateButton.IsEnabled = idle && selected?.Targets.Count > 0;
        CopyAll.IsEnabled = Save.IsEnabled = idle && output?.Scenarios.Any(s=>MissingOnly.IsChecked!=true || s.Status!="Existing")==true;
        CopyOne.IsEnabled = idle && output?.Code.Length > 0;
    }

    void ClearPreview()
    {
        output = null;
        Editor.Text = "";
        Scenarios.ItemsSource = null;
        Notes.Text = "";
        RefreshButtons();
    }

    async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "C# solution or project|*.sln;*.slnx;*.csproj",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
            return;
        await Busy(async ct =>
        {
            var status = new Progress<string>(s => Status.Text = s);
            
            var next = await Task.Run(() => Index.Load(dialog.FileName, status, ct), ct);
            var previous = index;
            index = next;
            selected = null;
            PathLabel.Text = dialog.FileName;
            coverage=null; coverageFile=null; testResults=null; resultsFile=null;
            Explorer.ItemsSource = new[]
            {
                next.Root
            };
            TargetPicker.ItemsSource = null;
            LoadLog.Text = string.Join("\n\n",next.Messages);
            Suites.ItemsSource = next.Suites.Count == 0 ? new object[]{"No test project · xUnit defaults"} : next.Suites;
            Suites.SelectedIndex = 0;
            ShowSelection();
            previous?.Dispose();
            Explorer.UpdateLayout();
            if (Explorer.ItemContainerGenerator.ContainerFromIndex(0)is TreeViewItem root)
                root.IsExpanded = true;
            Status.Text = $"Loaded {next.Root.Children.Count} C# projects · {next.Suites.Sum(s => s.Tests.Count)} existing tests · {next.Messages.Count} diagnostics";
        });
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => work?.Cancel();
    async void Node_Changed(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        var node=e.NewValue as Node;
        syncingPicker=true;
        try
        {
            var choices=new List<Node>();
            if(node!=null && node.Targets.Count>0)
            {
                choices.Add(node);
                if(node.Kind!="Member")
                    choices.AddRange(Members(node));
            }
            TargetPicker.ItemsSource=choices;
            TargetPicker.SelectedIndex=choices.Count>0?0:-1;
        }
        finally { syncingPicker=false; }
        await SelectTarget(node);
    }

    static IEnumerable<Node> Members(Node node)
    {
        foreach(var child in node.Children)
        {
            if(child.Kind=="Member")yield return child;
            else foreach(var member in Members(child))yield return member;
        }
    }

    async void Target_Changed(object sender, SelectionChangedEventArgs e)
    {
        if(!syncingPicker && TargetPicker.SelectedItem is Node node)await SelectTarget(node);
    }

    async Task SelectTarget(Node? node)
    {
        selected=node;
        if(index?.Suites.Count>0 && selected?.Targets.FirstOrDefault() is {} target)
            Suites.SelectedItem=index.Preferred(target);
        ShowSelection();
        if(selected?.Kind=="Member" && work==null)await GenerateSelected();
    }

    void ShowSelection()
    {
        if (!IsInitialized)
            return;
        ClearPreview();
        RefreshNotes();
        var tests = selected == null ? [] : index?.ExistingFor(selected.Targets).ToList() ?? [];
        Save.Content = Suites.SelectedItem is TestSuite ? "Save to project…" : "Save class as…";
        Mapped.ItemsSource = tests;
        MappedCount.Text = selected?.Targets.Count > 0 ? $"{tests.Count} mapped tests · {selected.Targets.Count} selected members" : selected?.SelectionHint ?? "Select a file, type or member.";
        Mapped.SelectedIndex = tests.Count == 0 ? -1 : 0;
        Source.Text = tests.FirstOrDefault()?.Source ?? "";
        Conventions.Text = (Suites.SelectedItem as TestSuite)?.Profile.ToString() ?? Profile.Default + " (fallback)";
    }

    void Suite_Changed(object sender, SelectionChangedEventArgs e) => ShowSelection();
    void Options_Click(object sender, RoutedEventArgs e) => ClearPreview();
    void Mapped_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Mapped.SelectedItem is Existing x)
        {
            Source.Text = x.Source;
            Source.ToolTip = x.Path + " · line " + x.Line;
        }
    }

    async void ImportCoverage_Click(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog {Filter="Cobertura coverage (*.xml)|*.xml"};
        if(dialog.ShowDialog()!=true)return;
        await Busy(async ct=>
        {
            coverage=await Task.Run(()=>ExecutedCoverage.Load(dialog.FileName),ct);
            coverageFile=Path.GetFileName(dialog.FileName);
            RefreshNotes();
            Status.Text="Loaded executed coverage from "+coverageFile+".";
        });
    }
    async void ImportResults_Click(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog {Filter="VSTest results (*.trx)|*.trx"};
        if(dialog.ShowDialog()!=true)return;
        await Busy(async ct=>{
            testResults=await Task.Run(()=>TestRunEvidence.Load(dialog.FileName),ct);
            resultsFile=Path.GetFileName(dialog.FileName);
            RefreshNotes();
        });
    }
    void RefreshNotes()
    {
        var lines=new List<string>();
        if(coverage!=null && selected!=null)
        {
            lines.Add("Executed coverage · "+coverageFile+" · match this report to the source revision");
            lines.AddRange(coverage.Describe(selected.Targets));
        }
        if(output!=null && testResults!=null)
        {
            lines.Add("Test execution · "+resultsFile+" · match this run to the generated revision");
            lines.AddRange(testResults.Describe(output,MissingOnly.IsChecked==true));
        }
        if(output!=null)
        {
            if(coverage==null)lines.Add("Executed branch coverage · Unknown. Import a Cobertura report from the generated revision.");
            lines.Add("Static analysis and expected behavior sources");
            lines.AddRange(output.Notes.Where(n=>!n.Contains(" / ") && !n.Contains("Needs evidence for")));
            lines.Add("Unverified paths and fixture requirements");
            lines.AddRange(output.Notes.Where(n=>n.Contains(" / ") || n.Contains("Needs evidence for")));
        }
        Notes.Text=string.Join("\n\n",lines);
    }

    async void Generate_Click(object sender, RoutedEventArgs e) => await GenerateSelected();

    async Task GenerateSelected()
    {
        if (index == null || selected == null)
            return;
        var targets = selected.Targets.ToList();
        var tests = index.ExistingFor(targets).ToList();
        var suite = Suites.SelectedItem as TestSuite;
        var missing = MissingOnly.IsChecked == true;
        await Busy(async ct =>
        {
            ClearPreview();
            Status.Text = "Analyzing paths and compiling the preview…";
            output = await Task.Run(() => Generator.Generate(targets, suite, tests, missing, ct), ct);
            Editor.Text = output.Code;
            Scenarios.ItemsSource = output.Outcomes.ToList();
            RefreshNotes();
            Tabs.SelectedIndex = output.Code.Length == 0 ? 2 : 0;
            int emitted=output.Scenarios.Count(s=>!missing || s.Status!="Existing");
            Status.Text = output.Code.Length==0
                ? selected.Label+" · "+(output.Notes.LastOrDefault()??"No eligible scenarios.")
                : $"{selected.Label} · {emitted} generated tests · {output.Outcomes.Count(row=>row.Status=="Blocked")} blocked attempts · {output.AnalysisGaps.Count(row=>row.Status=="Analysis gap")} additional analysis gaps" + (suite==null?" · xUnit defaults":"");
        });
    }

    void Scenario_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Scenarios.SelectedItem is Scenario row && Editor.Text.IndexOf(row.Name, StringComparison.Ordinal)is int offset && offset >= 0)
        {
            Editor.CaretOffset = offset;
            Editor.ScrollToLine(Editor.Document.GetLineByOffset(offset).LineNumber);
        }
    }

    void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            Status.Text = "Copied to clipboard.";
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
        }
    }

    void CopyAll_Click(object sender, RoutedEventArgs e) => Copy(Editor.Text);
    void CopyOne_Click(object sender, RoutedEventArgs e)
    {
        if (Tabs.SelectedIndex == 1 && Scenarios.SelectedItem is Scenario row)
        {
            if(row.Source.Length==0)Status.Text=row.Evidence;
            else Copy(row.Source);
            return;
        }

        var pos = Editor.CaretOffset;
        var method = CSharpSyntaxTree.ParseText(Editor.Text).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.FullSpan.Contains(pos));
        if (method != null)
        {
            var original=output?.Scenarios.FirstOrDefault(s=>s.Name==method.Identifier.ValueText);
            Copy(original!=null && Editor.Text==output?.Code ? original.Source : method.ToString());
        }
        else
            Status.Text = "Place the caret inside a test method or select a scenario.";
    }

    async void ExportProject_Click(object sender,RoutedEventArgs e)
    {
        if(selected==null || selected.Targets.Count==0)return;
        var dialog=new OpenFolderDialog{Title="Choose a parent folder for the generated xUnit project"};
        if(dialog.ShowDialog()!=true)return;
        var targets=selected.Targets.ToArray();
        await Busy(async ct=>
        {
            var progress=new Progress<string>(s=>Status.Text=s);
            var project=await Task.Run(()=>RunnableProject.Export(targets,dialog.FolderName,progress,ct),ct);
            Status.Text="Built "+project;
        });
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (output == null)
            return;
        var folder = Path.GetDirectoryName((Suites.SelectedItem as TestSuite)?.Project.FilePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"Tests.cs"));
        var dialog = new SaveFileDialog
        {
            Filter = "C# source|*.cs",
            InitialDirectory = folder,
            FileName = output.ClassName + ".cs",
            DefaultExt = ".cs",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog() != true)
            return;
        var temporary = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, "." + Guid.NewGuid() + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, Editor.Text);
            File.Move(temporary, dialog.FileName, true);
            Status.Text = "Saved " + dialog.FileName + ". Reopen the solution to refresh the test index.";
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
