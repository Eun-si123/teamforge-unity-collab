using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

public partial class HostRecoveryWindow : Window
{
    private readonly RuntimeTrustPins _pins;
    private readonly CancellationTokenSource _lifetime;
    private HostRecoveryProcess? _worker;
    private ReconciliationReceiptRequest? _round;
    private readonly Dictionary<string,JsonElement> _receipts=new(StringComparer.Ordinal);
    private Task? _operation;
    private bool _closing;
    private bool _closed;
    private bool _initialized;
    private bool _cleanupUncertain;
    public bool FinalizationAttempted {get;private set;}
    public bool CleanupUncertain=>_cleanupUncertain;

    public HostRecoveryWindow(RuntimeTrustPins pins,CancellationToken token)
    {
        _pins=pins;
        _lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        InitializeComponent();
        _initialized=true;
        UpdateControls();
    }

    private HostRecoveryTransition? Selection=>TransitionsBox.SelectedItem as HostRecoveryTransition;
    private bool Busy=>_operation is {IsCompleted:false};
    private bool Idle=>!_closing&&!Busy&&!_cleanupUncertain;
    private bool Stopped=>StoppedBox.IsChecked==true;
    private int ParticipantCount=>_round?.Challenge.GetProperty("body").GetProperty("participants").GetArrayLength()??0;
    private void Inputs_Changed(object sender,RoutedEventArgs e)
    {
        if(_initialized)UpdateControls();
    }
    private void UpdateControls()
    {
        if(!_initialized)return;
        var open=_round is not null;
        BrowseButton.IsEnabled=Idle&&!open;
        StoppedBox.IsEnabled=Idle&&!open;
        InspectButton.IsEnabled=Idle&&!open&&Stopped&&!string.IsNullOrEmpty(RootBox.Text);
        TransitionsBox.IsEnabled=Idle&&!open;
        StartButton.IsEnabled=Idle&&!open&&Stopped&&Selection?.Ready==true;
        ExportButton.IsEnabled=StartButton.IsEnabled;
        RoundPanel.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        CopyButton.IsEnabled=Idle&&open;
        AddButton.IsEnabled=Idle&&open;
        ClearButton.IsEnabled=Idle&&open;
        ReceiptBox.IsEnabled=Idle&&open;
        RosterBox.IsEnabled=Idle&&open;
        DeclineButton.IsEnabled=Idle&&open;
        FinalizeButton.IsEnabled=Idle&&open&&Stopped&&RosterBox.IsChecked==true&&_receipts.Count==ParticipantCount;
        TargetText.Text=Selection is { } selected
            ? $"Target descriptor: {selected.Target}\n"+(selected.Ready?"Both retained signed versions verified.":"This state cannot issue a recovery round. Preserve files and inspect with the Host operator.")
            : "";
        ReceiptCountText.Text=$"Collected {_receipts.Count} of {ParticipantCount} receipts (signatures verified at finalization).";
    }

    private void Browse_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||_round is not null)return;
        var picker=new OpenFolderDialog{Title="Select existing Host managed folder",Multiselect=false};
        if(picker.ShowDialog(this)!=true||!Idle)return;
        RootBox.Text=picker.FolderName;
        TransitionsBox.ItemsSource=null;
        StoppedBox.IsChecked=false;
        UpdateControls();
    }

    private async Task RunAsync(Func<CancellationToken,Task> action)
    {
        if(!Idle)return;
        // Publish the busy state before calling the operation (even before
        // its first await), so nested dispatcher events cannot start another.
        var settled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operation=settled.Task;
        UpdateControls();
        try { await action(_lifetime.Token); }
        catch(Exception e) when(e is IOException or InvalidDataException or InvalidOperationException or
            UnauthorizedAccessException or OperationCanceledException or JsonException or RuntimeVerificationException or
            Win32Exception or System.Security.Cryptography.CryptographicException or COMException or ArgumentException or TimeoutException)
        {
            if(!_closing)StatusText.Text="Recovery operation could not complete or be confirmed. Keep writers stopped, preserve both versions and inspect the recovery state before retrying.";
            await ResetRoundAsync();
            TransitionsBox.ItemsSource=null;
        }
        finally { settled.TrySetResult();_operation=null;UpdateControls(); }
    }

    private async void Inspect_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||!Stopped||_round is not null)return;
        await RunAsync(async token=>{
            TransitionsBox.ItemsSource=null;
            StatusText.Text="Checking the existing database and retained signed versions…";
            _worker=await HostRecoveryProcess.StartAsync(AppContext.BaseDirectory,_pins,RootBox.Text,null,token);
            var observation=await _worker.InspectAsync(token);
            var reports=HostRecoveryReview.ParseInspection(observation);
            var forwardNotice=HostRecoveryReview.ReadForwardRecoveryNotice(observation);
            if(!await ResetRoundAsync())return;
            if(_closing)return;
            TransitionsBox.ItemsSource=reports;
            if(reports.Count==1)TransitionsBox.SelectedIndex=0;
            StatusText.Text=reports.Count==0?"No pending database journal was reported. This is not authorization to resume Unity.":"Review the pending transition. Only a verified matching Host pointer can issue a round.";
            if(forwardNotice.Length>0)StatusText.Text+="\n"+forwardNotice+"\nUse the documented local Host recovery commands. Keep writers stopped.";
        });
    }

    private void Export_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||!Stopped||_round is not null||Selection is not {Ready:true} selected)return;
        try
        {
            Clipboard.SetText(HostRecoveryReview.ExportInspectionRequest(selected));
            StatusText.Text="Public inspection request copied. It is not authorization to select a version or resume.";
        }
        catch(COMException){StatusText.Text="Clipboard unavailable. Try copying again.";}
    }

    private async void Start_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||!Stopped||_round is not null||Selection is not {Ready:true} selected)return;
        await RunAsync(async token=>{
            StatusText.Text="Issuing a fresh signed round using the existing database…";
            _worker=await HostRecoveryProcess.StartAsync(AppContext.BaseDirectory,_pins,RootBox.Text,selected.Request.TransitionId,token);
            _round=HostRecoveryReview.ParseRound(await _worker.ReadRoundAsync(token),selected);
            if(_closing)return;
            var body=_round.Challenge.GetProperty("body");
            var expiry=DateTimeOffset.FromUnixTimeMilliseconds(body.GetProperty("expiresAtUnixMs").GetInt64()).ToLocalTime();
            RoundText.Text=$"Target: {selected.Stage}, revision {body.GetProperty("targetBaselineRevision").GetInt64()}\n"+
                $"Round expires: {expiry:G}\nEnrolled participants:\n"+
                string.Join("\n",body.GetProperty("participants").EnumerateArray().Select(p=>p.GetProperty("participantId").GetString()));
            RosterBox.IsChecked=false;
            StatusText.Text="Round issued. Keep the Host worker and all other writers in the required state.";
        });
    }

    private void Copy_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||_round is null)return;
        if(_round.Challenge.GetProperty("body").GetProperty("expiresAtUnixMs").GetInt64()<=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        {StatusText.Text="This round expired. Cancel it and inspect again.";return;}
        try {Clipboard.SetText(_round.Challenge.GetRawText());StatusText.Text="Public challenge copied. Share it with enrolled Guests.";}
        catch(COMException){StatusText.Text="Clipboard unavailable. Try copying again.";}
    }

    private void Add_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||_round is null)return;
        try
        {
            var receipt=HostRecoveryReview.ParseReceipt(_round,ReceiptBox.Text);
            var id=receipt.GetProperty("participantId").GetString()!;
            if(!_receipts.TryAdd(id,receipt))throw new InvalidDataException("Duplicate receipt.");
            ReceiptList.Items.Add(id);
            ReceiptBox.Clear();
            RosterBox.IsChecked=false;
            StatusText.Text="Receipt collected. The live worker will verify its signature and current round at finalization.";
        }
        catch(InvalidDataException){StatusText.Text="Invalid, duplicate or expired receipt. Check the current round and target with the Guest.";}
        UpdateControls();
    }

    private void ClearReceipts()
    {
        _receipts.Clear();ReceiptList.Items.Clear();ReceiptBox.Clear();RosterBox.IsChecked=false;
    }
    private void Clear_Click(object sender,RoutedEventArgs e)
    {
        if(Idle){ClearReceipts();UpdateControls();}
    }

    private async void Finalize_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||!Stopped||_round is not { } round||_worker is not { } worker||RosterBox.IsChecked!=true)return;
        string confirmation;
        try {confirmation=HostRecoveryReview.PrepareConfirmation(round,_receipts.Values);}
        catch(InvalidDataException){StatusText.Text="Receipt bundle is incomplete, inconsistent or expired. Check receipts or cancel and issue a new round.";return;}
        await RunAsync(async token=>{
            if(MessageBox.Show(this,"Finalize this exact signed recovery round with the complete roster? Keep Unity closed. This does not authorize automatic resume.",
                "Confirm Host recovery",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes||_closing)return;
            FinalizationAttempted=true;
            StatusText.Text="Verifying current signed receipts and finalizing the durable recovery record…";
            HostRecoveryReview.ValidateFinalized(await worker.ConfirmAsync(confirmation,token),round);
            if(!await ResetRoundAsync())return;
            TransitionsBox.ItemsSource=null;
            StatusText.Text="Recovery finalized. Recheck the Host recovery records, then use normal verified startup and fresh invites. Do not automatically open Unity.";
        });
    }

    private async Task<bool> ResetRoundAsync()
    {
        var worker=_worker;_worker=null;_round=null;
        ClearReceipts();
        try { if(worker is not null)await worker.DisposeAsync();return true; }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            OperationCanceledException or Win32Exception or TimeoutException)
        {
            _cleanupUncertain=true;
            StatusText.Text="Could not confirm the recovery worker has exited. Do not restart the Coordinator. Close this tool and verify the owned recovery process and journal.";
            return false;
        }
    }

    private async void Decline_Click(object sender,RoutedEventArgs e)
    {
        if(!Idle||_round is null)return;
        await RunAsync(async _=>{if(await ResetRoundAsync()){TransitionsBox.ItemsSource=null;StatusText.Text="Round closed. Inspect again before issuing a fresh round.";}});
    }

    internal void RequestClose()
    {
        if(!_closed&&!_closing)Close();
    }
    private void Close_Click(object sender,RoutedEventArgs e)=>RequestClose();
    private async void Window_Closing(object? sender,CancelEventArgs e)
    {
        if(_closed)return;
        e.Cancel=true;
        if(_closing)return;
        _closing=true;
        _lifetime.Cancel();
        UpdateControls();
        try
        {
            if(_operation is { } pending)await pending;
            await ResetRoundAsync();
        }
        finally
        {
            _lifetime.Dispose();_closed=true;
            // The initial cancelled Closing event must unwind first.
            _=Dispatcher.BeginInvoke(new Action(Close));
        }
    }
}
