using System.Collections.ObjectModel;
using System.Windows.Input;

namespace KYNOVELT.Desktop.Layout.Tests;

internal sealed class MemoryLayoutData
{
    public string MemorySearchQuery { get; set; } = "";
    public string[] MemoryCategories { get; } = ["UserPreference", "ProjectFact"];
    public string NewMemoryCategory { get; set; } = "UserPreference";
    public string NewMemoryKey { get; set; } = "";
    public string NewMemoryContent { get; set; } = "";
    public ObservableCollection<object> MemoryEntries { get; } = [];
    public ObservableCollection<object> SkillEntries { get; } = [];
    public ICommand AddMemoryCommand => LayoutCommand.Disabled;
}

internal sealed class GraphicalLayoutData
{
    public string ComputerUseBadge { get; init; } = "Computer Use: Off";
    public string WorkPauseLabel => "Pause";
    public string ModeLabel => "Ask Me";
    public string ActiveTargetPointerText => "No target lock";
    public string CapabilityBadgeLabel => "View only";
    public string GraphicalStatus => "Graphical access is off.";
    public string CalculatorStatus => "Calculator access is off.";
    public string VisionAvailability => "No connected model.";
    public string WindowNotice => "No window selected.";
    public string EnrolledWindowNames => "No enrolled windows.";
    public bool ViewOnlyMode { get; set; } = true;
    public bool AllowTakeControl { get; set; }
    public bool AllowPointerClick { get; set; }
    public bool AllowKeyboardType { get; set; }
    public bool AllowScroll { get; set; }
    public bool AllowVisionFollowUp { get; set; }
    public bool CanPickWindow => true;
    public bool CanOpenPractice => true;
    public bool CanInspectCalculator => true;
    public bool CanReviewDesktopImage => false;
    public bool CanAuthorizeGraphical => false;
    public bool CanClosePractice => false;
    public bool CanAuthorizeCalculator => false;
    public bool CanStartCalculator => false;
    public bool CanRevokeCalculator => false;
    public bool CanBeginVisionObjective => false;
    public bool HasGraphicalGrant => false;
    public bool HasGraphicalPreview => false;
    public bool HasGraphicalRun => false;
    public bool HasEnrolledWindows => false;
    public bool HasVisionReply => false;
    public bool Busy => false;
    public object? DesktopPreview => null;
    public object[] WindowChoices { get; } = [];
    public object? WindowChoice { get; set; }
    public ObservableCollection<object> TimelineNodes { get; } = [];
    public string ComputerUseCommandInput { get; set; } = "";
    public string ComputerUsePlanText => "";
    public string VoiceStateLabel => "Idle";
    public bool ShowVoiceDestinationCaption => false;
    public string MicButtonLabel => "Mute mic";
    public double AudioLevel => 0;
    public ICommand PreviewComputerUsePlanCommand => LayoutCommand.Disabled;
    public ICommand ExecuteComputerUseTaskCommand => LayoutCommand.Disabled;
    public ICommand RevokeGraphical => LayoutCommand.Disabled;
    public ICommand Emergency => LayoutCommand.Enabled;
    public ICommand PauseResume => LayoutCommand.Enabled;
    public ICommand ToggleVoiceModeCommand => LayoutCommand.Enabled;
    public ICommand ToggleMicCommand => LayoutCommand.Enabled;
    public ICommand InterruptVoiceCommand => LayoutCommand.Disabled;
}

internal sealed class VoiceLayoutData
{
    public string VoiceModelStatus => "Parakeet TDT English is ready in this offline layout fixture.";
    public string VoiceRecognitionEngine => "Parakeet TDT (English)";
    public string MicrophoneDiagnosticText => "Sample diagnostic · peak −18 dBFS · Parakeet TDT (English) · Open Microsoft Edge.";
    public string FloatingVoiceState => ShowFloatingVoiceCaption ? "speaking" : "listening";
    public bool ShowFloatingVoiceCaption { get; set; }
    public string FloatingVoiceCaption => "Opening Microsoft Edge.";
    public string ModeLabel => "Ask Me";
    public string VoiceLanguageBadge => "EN";
    public bool HasVoiceEmotion => false;
    public string VoiceStateLabel => "Idle";
    public string AiCoreState => "idle";
    public double AudioLevel { get; init; }
    public string PerformanceQualityKey => "balanced";
    public bool MicMuted => false;
    public bool HasVoiceTranscript { get; set; } = true;
    public bool HasVoiceReply { get; set; } = true;
    public bool HasVoiceContent { get; set; } = true;
    public bool ShowVoiceTranscriptCaption => HasVoiceTranscript;
    public bool ShowVoiceReplyCaption => HasVoiceReply && !HasVoiceTranscript;
    public object[] VoiceWaveformLeft { get; } = Enumerable.Range(0, 15).Select(index => (object)new { Height = 8 + index * 2, Opacity = .65 }).ToArray();
    public IEnumerable<object> VoiceWaveformRight => VoiceWaveformLeft.Reverse();
    public string LiveTranscription => "Synthetic text for layout verification. No microphone was opened.";
    public string VoiceDisplayReply => "This fixture response stays in the window. No request or playback was made.";
    public bool IsStreamingReply => true;
    internal const string FixtureVocabulary = "KYNOVELT\nGitHub\nWPF\nPowerShell";
    public string VoiceVocabulary { get; set; } = FixtureVocabulary;
    public int SettingsTabIndex { get; set; } = 2;
    public bool Editable => true;
    public bool Dark => true;
    public string StorageStatus => "";
    public string SaveProfileLabel => "Save profile";
    public string FormTitle => "Provider";
    public string Feedback => "";
    public string SelectedVoiceEngine { get; set; } = "Windows SAPI";
    public string[] VoiceSpeakerChoices { get; } = ["System default"];
    public string SelectedVoiceSpeaker { get; set; } = "System default";
    public bool VoiceDraftOnly { get; set; }
    public bool VoicePackMissing => true;
    public bool UsesWindowsVoiceRecognition => false;
    public bool CanChangeVoiceModel => true;
    public string[] EnglishVoiceModels { get; } = ["Automatic", "Whisper Small EN", "Parakeet TDT"];
    public int EnglishVoiceModelIndex { get; set; }
    public string[] VoiceRecognitionLanguages { get; } = ["Auto", "English (en)"];
    public int VoiceRecognitionLanguageIndex { get; set; } = 1;
    public bool AutoSpeakReplies { get; set; } = true;
    public bool CanConfigureVoice => true;
    public string VoiceConversationDestination => "Start Listening sends transcripts to https://api.example.test/v1/responses.";
    public double VoiceVolume { get; set; } = 70;
    public double VoiceSpeed { get; set; } = 1;
    public string VoiceListenButtonLabel => "Start Listening";
    public string MicButtonLabel => "Mute mic";
    public ICommand Emergency => LayoutCommand.Enabled;
    public ICommand ToggleVoiceModeCommand => LayoutCommand.Enabled;
    public ICommand ToggleVoiceListeningCommand => LayoutCommand.Enabled;
    public ICommand ToggleMicCommand => LayoutCommand.Enabled;
    public ICommand UseVoiceDraftCommand => LayoutCommand.Enabled;
    public ICommand OpenVoiceAudioSettingsCommand => LayoutCommand.Enabled;
    public ICommand DownloadVoiceModelsCommand => LayoutCommand.Enabled;
    public ICommand DownloadMultilingualVoiceCommand => LayoutCommand.Enabled;
    public ICommand ReadLastReplyCommand => LayoutCommand.Disabled;
    public ICommand TestVoiceSpeechCommand => LayoutCommand.Enabled;
    public ICommand InterruptVoiceCommand => LayoutCommand.Enabled;
}

internal sealed class CapsuleLayoutData
{
    public bool Busy { get; set; }
    public bool CanReview { get; init; }
    public bool CanApproveInline => CanReview;
    public bool CanAlwaysAllowApplication => CanReview;
    public bool InWorkMode => true;
    public bool CapsuleSendVisible => !Busy;
    public bool CanEditTaskMessage => true;
    public bool Editable => !Busy;
    public bool CapsuleReadOnly => false;
    public bool ViewOnlyMode => false;
    public bool HasWorkBarResult => false;
    public bool HasForegroundAttention => false;
    public string CapsulePermissionLabel => "Ask";
    public string ModeLabel => "Ask Me";
    public string BarInput { get; set; } = "";
    public string WorkBarStatus => CanReview ? "Waiting for approval" : "Focusing Microsoft Edge";
    public object Inspected { get; } = new
    {
        Proposal = "Focus Microsoft Edge", LatestStep = new { IsActiveStep = true, ElapsedLabel = "84 ms" }
    };
    public string PendingReviewTitle => "Focus Microsoft Edge";
    public string PendingReviewTarget => "Microsoft Edge";
    public ICommand PauseResume => LayoutCommand.Enabled;
    public string WorkPauseLabel => "Pause";
    public bool IsPaused => false;
    public ICommand OpenFullWorkspace => LayoutCommand.Enabled;
    public string PerformanceQualityKey => "lite";
    public ICommand ToggleVoiceModeCommand => LayoutCommand.Enabled;
    public ICommand Emergency => LayoutCommand.Enabled;
    public ICommand SubmitWork => LayoutCommand.Enabled;
    public ICommand Cancel => LayoutCommand.Enabled;
    public ICommand ApprovePending => LayoutCommand.Enabled;
    public ICommand DenyPending => LayoutCommand.Enabled;
    public ICommand AlwaysAllowApplication => LayoutCommand.Enabled;
}

internal sealed class LayoutCommand(bool enabled) : ICommand
{
    public static readonly LayoutCommand Enabled = new(true), Disabled = new(false);
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => enabled;
    public void Execute(object? parameter) => throw new InvalidOperationException("Layout fixtures must not execute commands.");
}
