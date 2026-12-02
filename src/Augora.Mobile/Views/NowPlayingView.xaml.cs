using System.ComponentModel;
using Augora.Mobile.Services;
using Augora.Mobile.ViewModels;

namespace Augora.Mobile.Views;

/// <summary>The full player screen.</summary>
public sealed partial class NowPlayingView : ContentView
{
    private readonly PlayerViewModel _viewModel = Ioc.Get<PlayerViewModel>();

    public NowPlayingView()
    {
        InitializeComponent();
        BindingContext = _viewModel;
        _viewModel.PropertyChanged += OnViewModelChanged;
        UpdateToggles();
    }

    public event Action? CloseRequested;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.PlayerName))
        {
            PlayingOnLabel.Text = Strings.PlayingOn(_viewModel.PlayerName);
        }
        else if (e.PropertyName is nameof(PlayerViewModel.Shuffle) or nameof(PlayerViewModel.Repeat) or nameof(PlayerViewModel.Autoplay))
        {
            UpdateToggles();
        }
    }

    private void UpdateToggles()
    {
        var accent = (Color)Application.Current!.Resources["Accent"];
        var quiet = (Color)Application.Current.Resources["TextSecondary"];
        ShuffleIcon.Fill = _viewModel.Shuffle ? accent : quiet;
        RepeatIcon.Fill = _viewModel.Repeat != Augora.Contracts.RepeatMode.Off ? accent : quiet;
        AutoplayIcon.Fill = _viewModel.Autoplay ? accent : quiet;
        AutoplayLabel.Text = Strings.Autoplay;
    }

    /// <summary>The artwork is a square as wide as the room allows.</summary>
    private void OnArtworkSizeChanged(object? sender, EventArgs e)
    {
        if (Artwork.Width > 0 && Math.Abs(Artwork.HeightRequest - Artwork.Width) > 1)
        {
            Artwork.HeightRequest = Artwork.Width;
        }
    }

    private void OnClose(object? sender, TappedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>Moves the stream to another player or group.</summary>
    private async void OnMove(object? sender, TappedEventArgs e)
    {
        var others = _viewModel.Players.Where(p => p.Available && !p.IsSelected).ToList();
        if (others.Count == 0)
        {
            await Ui.AlertAsync(Strings.MoveTo, Strings.NoOtherPlayers);
            return;
        }

        var choice = await Ui.ChooseAsync(Strings.MoveTo, others.Select(p => p.Name).ToArray());
        if (others.FirstOrDefault(p => p.Name == choice) is { } target)
        {
            await _viewModel.TransferAsync(target);
        }
    }

    private async void OnPlayPause(object? sender, TappedEventArgs e) => await _viewModel.PlayPauseAsync();

    private async void OnNext(object? sender, TappedEventArgs e) => await _viewModel.NextAsync();

    private async void OnPrevious(object? sender, TappedEventArgs e) => await _viewModel.PreviousAsync();

    private async void OnShuffle(object? sender, TappedEventArgs e) => await _viewModel.ToggleShuffleAsync();

    private async void OnAutoplay(object? sender, TappedEventArgs e) => await _viewModel.ToggleAutoplayAsync();

    private async void OnRepeat(object? sender, TappedEventArgs e) => await _viewModel.CycleRepeatAsync();

    private void OnSeekStarted(object? sender, EventArgs e) => _viewModel.BeginSeek();

    private async void OnSeekCompleted(object? sender, EventArgs e) => await _viewModel.SeekAsync(SeekSlider.Value);

    private async void OnVolumeCompleted(object? sender, EventArgs e) => await _viewModel.SetVolumeAsync(((Slider)sender!).Value);
}
