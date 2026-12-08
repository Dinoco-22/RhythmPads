using System.Diagnostics;
using Plugin.Maui.Audio;

namespace RhythmPads.Pages;

public partial class MainPage : ContentPage
{
    // Representa cada evento musical de la partitura (Beatmap)
    private sealed class BeatNote
    {
        public int PadIndex { get; init; }          // 0..5
        public double StartTimeMs { get; init; }    // Milisegundo exacto de golpe
        public double HoldDurationMs { get; init; } // 0 = toque rápido, mayor a 0 = mantener presionado
        public bool IsAnticipated { get; set; }
        public bool IsHit { get; set; }
        public bool IsHoldAwarded { get; set; }
        public bool IsMissed { get; set; }
    }

    // Controles visuales de los 6 pads
    private readonly Border[] _padBorders;
    private readonly BoxView[] _padFills;
    private readonly Label[] _padBadges;
    private readonly Label[] _padDurations;

    // Audio de los 6 pads y pista de fondo opcional
    private readonly IAudioPlayer?[] _audioPlayers = new IAudioPlayer?[6];
    private IAudioPlayer? _backingTrackPlayer;
    private bool _audioLoaded = false;

    private readonly string[] _audioFiles =
    {
        "bateriar.mp3",
        "pianor.mp3",
        "teclado1r.mp3",
        "teclador.mp3",
        "teclador2.mp3",
        "trompetar.mp3"
    };

    private readonly string[] _padNames =
    {
        "BATERÍA", "PIANO", "TECLADO 1", "TECLADO", "TECLADO 2", "TROMPETA"
    };

    private readonly string[] _defaultDurationTexts =
    {
        "GOLPE RÁPIDO", "TOQUE / HOLD", "MANTENER", "MANTENER", "MANTENER", "MANTENER"
    };

    // true = sonido percusivo completo; false = se corta suavemente al soltar
    private readonly bool[] _isPercussive =
    {
        true, false, false, false, false, false
    };

    private readonly Color[] _neonColors =
    {
        Color.FromArgb("#00F0FF"), // 01 Batería
        Color.FromArgb("#FF2A85"), // 02 Piano
        Color.FromArgb("#39FF14"), // 03 Teclado 1
        Color.FromArgb("#FF7A00"), // 04 Teclado
        Color.FromArgb("#B84DFF"), // 05 Teclado 2
        Color.FromArgb("#FFE600")  // 06 Trompeta
    };

    private readonly Color[] _idleBorderColors =
    {
        Color.FromArgb("#1E3A47"),
        Color.FromArgb("#471E35"),
        Color.FromArgb("#204724"),
        Color.FromArgb("#4A2E19"),
        Color.FromArgb("#35204D"),
        Color.FromArgb("#47421B")
    };

    // Parámetros rítmicos de California Love (92 BPM)
    private const double Bpm = 92.0;
    private const double BeatMs = 60000.0 / Bpm;          // 652.17 ms por pulso
    private const double AnticipationLeadMs = BeatMs * 2; // Avisa 2 pulsos (1304 ms) antes
    private const double HitWindowMs = 220.0;             // Tolerancia táctil (±220 ms)
    private const double PerfectWindowMs = 95.0;          // Precisión perfecta (±95 ms)
    private const double AudioOffsetMs = 0.0;             // Ajuste fino si hay retraso Bluetooth/bocina

    // Estado del juego y cronómetro maestro
    private readonly Stopwatch _songClock = new();
    private CancellationTokenSource? _gameLoopCts;
    private List<BeatNote> _beatmap = new();
    private bool _isSongPlaying = false;

    // Estado individual de cada pad
    private readonly bool[] _isPadHeld = new bool[6];
    private readonly double[] _padPressTimestampMs = new double[6];
    private readonly BeatNote?[] _activeNoteOnPad = new BeatNote?[6];
    private readonly CancellationTokenSource?[] _freeHoldTokens = new CancellationTokenSource?[6];
    private readonly CancellationTokenSource?[] _fadeTokens = new CancellationTokenSource?[6];

    private int _score = 0;
    private int _combo = 1;

    public MainPage()
    {
        InitializeComponent();

        _padBorders = new[] { PadBorder1, PadBorder2, PadBorder3, PadBorder4, PadBorder5, PadBorder6 };
        _padFills = new[] { PadFill1, PadFill2, PadFill3, PadFill4, PadFill5, PadFill6 };
        _padBadges = new[] { PadBadge1, PadBadge2, PadBadge3, PadBadge4, PadBadge5, PadBadge6 };
        _padDurations = new[] { PadDuration1, PadDuration2, PadDuration3, PadDuration4, PadDuration5, PadDuration6 };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (_audioLoaded)
            return;

        try
        {
            // 1. Cargar los 6 instrumentos en memoria RAM
            for (int i = 0; i < _audioFiles.Length; i++)
            {
                var stream = await FileSystem.OpenAppPackageFileAsync(_audioFiles[i]);
                _audioPlayers[i] = AudioManager.Current.CreatePlayer(stream);
            }

            // 2. Intentar cargar la pista base opcional "california_love.mp3"
            try
            {
                var trackStream = await FileSystem.OpenAppPackageFileAsync("california_love.mp3");
                _backingTrackPlayer = AudioManager.Current.CreatePlayer(trackStream);
                _backingTrackPlayer.Volume = 0.55; // Volumen balanceado para que tus pads destaquen encima
            }
            catch
            {
                _backingTrackPlayer = null;
            }

            _audioLoaded = true;
            FeedbackLabel.Text = "LISTO PARA TOCAR";
            SequenceHintLabel.Text = _backingTrackPlayer != null
                ? "Pista instrumental lista · Pulsa INICIAR SECUENCIA"
                : "6 pads listos · Pulsa INICIAR SECUENCIA (92 BPM)";
        }
        catch (Exception ex)
        {
            FeedbackLabel.Text = "ERROR AL CARGAR AUDIO";
            FeedbackLabel.TextColor = Colors.Red;
            SequenceHintLabel.Text = ex.Message;
        }
    }

    // Genera la partitura (Beatmap) estructurada en pulsos de 92 BPM
    private List<BeatNote> BuildCaliforniaLoveBeatmap()
    {
        var notes = new List<BeatNote>();

        // Función local para agregar notas indicando el número de pulso (beat) y duración en pulsos
        void AddNote(int padIndex, double beatNumber, double holdBeats = 0)
        {
            notes.Add(new BeatNote
            {
                PadIndex = padIndex,
                StartTimeMs = beatNumber * BeatMs,
                HoldDurationMs = holdBeats * BeatMs
            });
        }

        // Compás 1 (Pulsos 0 al 3): Cuenta regresiva visual de preparación (1 - 2 - 3 - 4)

        // Compás 2 (Pulsos 4 al 7): Entrada de Batería y Piano G-Funk
        AddNote(0, 4.0, 0);    // Batería golpe 1
        AddNote(1, 5.0, 1.0);  // Piano (mantener 1 pulso)
        AddNote(0, 6.5, 0);    // Batería contratiempo
        AddNote(1, 7.0, 1.0);  // Piano (mantener 1 pulso)

        // Compás 3 (Pulsos 8 al 11): Entra Teclado 1 con nota sostenida
        AddNote(0, 8.0, 0);    // Batería
        AddNote(2, 9.0, 1.5);  // Teclado 1 (mantener 1.5 pulsos)
        AddNote(0, 11.0, 0);   // Batería

        // Compás 4 (Pulsos 12 al 15): Respuesta con Teclado y Trompeta
        AddNote(3, 12.0, 1.5); // Teclado (mantener 1.5 pulsos)
        AddNote(0, 14.0, 0);   // Batería
        AddNote(5, 15.0, 1.5); // Trompeta cierre de frase

        // Compás 5 (Pulsos 16 al 19): Patrón rítmico completo
        AddNote(0, 17.0, 0);   // Batería
        AddNote(4, 18.0, 1.5); // Teclado 2 (mantener 1.5 pulsos)
        AddNote(0, 20.0, 0);   // Batería

        // Compás 6 (Pulsos 21 al 24): Combinación final
        AddNote(1, 21.0, 1.0); // Piano
        AddNote(0, 22.5, 0);   // Batería
        AddNote(5, 23.5, 2.0); // Trompeta final larga (2 pulsos)

        return notes;
    }

    // Inicia o detiene la secuencia sincronizada
    private async void OnPlaySongClicked(object? sender, EventArgs e)
    {
        if (_isSongPlaying)
        {
            StopSongSequence("SECUENCIA DETENIDA");
            return;
        }

        _isSongPlaying = true;
        _score = 0;
        _combo = 1;
        ScoreLabel.Text = "0000";
        ComboLabel.Text = "x1";
        ResetAllPadsVisuals();

        _beatmap = BuildCaliforniaLoveBeatmap();

        PlaySongButton.Text = "DETENER SECUENCIA";
        PlaySongButton.TextColor = Color.FromArgb("#FF2A85");
        PlaySongButton.BorderColor = Color.FromArgb("#FF2A85");

        FeedbackLabel.Text = "¡PREPÁRATE! 1 - 2 - 3 - 4";
        FeedbackLabel.TextColor = Color.FromArgb("#00F0FF");
        SequenceHintLabel.Text = "Observa qué pad se ilumina antes de tocar";

        // Arrancar pista de fondo (si existe) y reloj maestro al mismo tiempo
        if (_backingTrackPlayer != null)
        {
            _backingTrackPlayer.Stop();
            _backingTrackPlayer.Seek(0);
            _backingTrackPlayer.Play();
        }

        _songClock.Restart();
        _gameLoopCts = new CancellationTokenSource();

        await RunGameLoopAsync(_gameLoopCts.Token);
    }

    // Bucle principal de sincronización (~60 veces por segundo)
    private async Task RunGameLoopAsync(CancellationToken token)
    {
        double endSongTimeMs = _beatmap.Max(n => n.StartTimeMs + n.HoldDurationMs) + 1200;

        try
        {
            while (!token.IsCancellationRequested && _isSongPlaying)
            {
                double nowMs = _songClock.Elapsed.TotalMilliseconds - AudioOffsetMs;

                // Animar barra de pulso en cada beat de 92 BPM
                double beatPhase = (nowMs % BeatMs) / BeatMs;
                BeatPulseBar.ScaleX = Math.Max(0, 1.0 - beatPhase);

                // Revisar cada nota de la partitura
                foreach (var note in _beatmap)
                {
                    // FASE 1: ANTICIPACIÓN (se ilumina 2 pulsos antes del golpe)
                    if (!note.IsAnticipated && !note.IsHit && !note.IsMissed &&
                        nowMs >= note.StartTimeMs - AnticipationLeadMs &&
                        nowMs < note.StartTimeMs)
                    {
                        note.IsAnticipated = true;
                        int p = note.PadIndex;

                        _padBorders[p].Stroke = _neonColors[p];
                        _padBorders[p].StrokeThickness = 3.5;
                        _padBadges[p].Text = $"0{p + 1} · ¡SIGUIENTE!";
                        _padDurations[p].Text = note.HoldDurationMs > 0
                            ? $"MANTENER {note.HoldDurationMs / 1000.0:0.0}s"
                            : "TOQUE RÁPIDO";
                        _padDurations[p].TextColor = _neonColors[p];

                        SequenceHintLabel.Text = note.HoldDurationMs > 0
                            ? $"Siguiente: {_padNames[p]} (Mantener presionado)"
                            : $"Siguiente: {_padNames[p]} (Golpe rápido)";
                    }

                    // FASE 2: MOMENTO EXACTO DEL GOLPE
                    if (!note.IsHit && !note.IsMissed &&
                        nowMs >= note.StartTimeMs &&
                        nowMs <= note.StartTimeMs + HitWindowMs)
                    {
                        int p = note.PadIndex;
                        _padBorders[p].Stroke = Colors.White;
                        _padBorders[p].StrokeThickness = 4;
                        _padBadges[p].Text = $"0{p + 1} · ¡AHORA!";
                    }

                    // FASE 3: LLENADO MIENTRAS SE MANTIENE PRESIONADO
                    if (note.IsHit && !note.IsHoldAwarded && note.HoldDurationMs > 0 &&
                        _isPadHeld[note.PadIndex] && _activeNoteOnPad[note.PadIndex] == note)
                    {
                        int p = note.PadIndex;
                        double heldMs = nowMs - _padPressTimestampMs[p];
                        double progress = Math.Min(1.0, heldMs / note.HoldDurationMs);
                        _padFills[p].ScaleY = progress;

                        if (progress >= 0.85)
                        {
                            note.IsHoldAwarded = true;
                            _score += 50 * _combo;
                            ScoreLabel.Text = _score.ToString("D4");
                            _padBadges[p].Text = $"0{p + 1} · ¡HOLD OK!";
                            FeedbackLabel.Text = $"¡HOLD COMPLETO! +{50 * _combo}";
                            FeedbackLabel.TextColor = Color.FromArgb("#39FF14");
                        }
                    }

                    // VERIFICACIÓN DE FALLO (si pasó la ventana sin que el usuario tocara)
                    if (!note.IsHit && !note.IsMissed && nowMs > note.StartTimeMs + HitWindowMs)
                    {
                        note.IsMissed = true;
                        _combo = 1;
                        ComboLabel.Text = "x1";
                        FeedbackLabel.Text = $"FALLO · {_padNames[note.PadIndex]}";
                        FeedbackLabel.TextColor = Color.FromArgb("#FF4D4D");

                        ResetSinglePadVisual(note.PadIndex);
                    }
                }

                if (nowMs >= endSongTimeMs)
                {
                    StopSongSequence($"¡FIN! PUNTUACIÓN: {_score}");
                    break;
                }

                await Task.Delay(16, token);
            }
        }
        catch (TaskCanceledException)
        {
            // Secuencia detenida manualmente por el usuario
        }
    }

    private void StopSongSequence(string finalMessage)
    {
        _isSongPlaying = false;
        _gameLoopCts?.Cancel();
        _songClock.Stop();
        _backingTrackPlayer?.Stop();
        BeatPulseBar.ScaleX = 0;

        ResetAllPadsVisuals();

        FeedbackLabel.Text = finalMessage;
        FeedbackLabel.TextColor = Color.FromArgb("#39FF14");
        SequenceHintLabel.Text = "Pulsa INICIAR SECUENCIA para volver a jugar";

        PlaySongButton.Text = "INICIAR SECUENCIA · CALIFORNIA LOVE";
        PlaySongButton.TextColor = Color.FromArgb("#39FF14");
        PlaySongButton.BorderColor = Color.FromArgb("#39FF14");
    }

    // Se ejecuta al tocar un pad (tanto en modo canción como en modo libre)
    private async void OnPadPressed(object? sender, EventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.ClassId, out int index))
            return;

        _isPadHeld[index] = true;
        _freeHoldTokens[index]?.Cancel();
        _fadeTokens[index]?.Cancel();

        // 1. Disparar el sonido del instrumento inmediatamente
        var player = _audioPlayers[index];
        if (player != null)
        {
            if (player.IsPlaying) player.Stop();
            player.Seek(0);
            player.Volume = 1.0;
            player.Play();
        }

        _padBorders[index].Scale = 0.96;

        // 2. Si la canción está corriendo, evaluar precisión contra el Beatmap
        if (_isSongPlaying)
        {
            double nowMs = _songClock.Elapsed.TotalMilliseconds - AudioOffsetMs;
            _padPressTimestampMs[index] = nowMs;

            // Buscar la nota más cercana para este pad dentro de la ventana permitida
            var targetNote = _beatmap
                .Where(n => n.PadIndex == index && !n.IsHit && !n.IsMissed &&
                            Math.Abs(nowMs - n.StartTimeMs) <= HitWindowMs)
                .OrderBy(n => Math.Abs(nowMs - n.StartTimeMs))
                .FirstOrDefault();

            if (targetNote != null)
            {
                targetNote.IsHit = true;
                _activeNoteOnPad[index] = targetNote;

                double errorMs = Math.Abs(nowMs - targetNote.StartTimeMs);
                if (errorMs <= PerfectWindowMs)
                {
                    int points = 100 * _combo;
                    _score += points;
                    _combo = Math.Min(8, _combo + 1);
                    FeedbackLabel.Text = $"¡PERFECTO! +{points}";
                    FeedbackLabel.TextColor = Color.FromArgb("#39FF14");
                }
                else
                {
                    int points = 50 * _combo;
                    _score += points;
                    _combo = Math.Min(8, _combo + 1);
                    FeedbackLabel.Text = $"¡BIEN! +{points}";
                    FeedbackLabel.TextColor = Color.FromArgb("#00F0FF");
                }

                ScoreLabel.Text = _score.ToString("D4");
                ComboLabel.Text = $"x{_combo}";
                _padBorders[index].Stroke = _neonColors[index];
                _padBadges[index].Text = targetNote.HoldDurationMs > 0
                    ? $"0{index + 1} · ¡SOSTÉN!"
                    : $"0{index + 1} · ¡ACIERTO!";
            }
            else
            {
                // Tocó fuera de tiempo o en un pad equivocado
                _combo = 1;
                ComboLabel.Text = "x1";
                FeedbackLabel.Text = "FUERA DE TIEMPO";
                FeedbackLabel.TextColor = Color.FromArgb("#FF7A00");
            }

            return;
        }

        // 3. Modo libre (cuando la canción no está activa)
        _padBorders[index].Stroke = _neonColors[index];
        _padBorders[index].StrokeThickness = 3.5;
        _padBadges[index].Text = $"0{index + 1} · SONANDO";
        FeedbackLabel.Text = $"{_padNames[index]} ACTIVO";
        FeedbackLabel.TextColor = _neonColors[index];

        var cts = new CancellationTokenSource();
        _freeHoldTokens[index] = cts;
        int elapsed = 0;

        try
        {
            while (elapsed < (int)BeatMs && !cts.Token.IsCancellationRequested)
            {
                await Task.Delay(16, cts.Token);
                elapsed += 16;
                _padFills[index].ScaleY = Math.Min(1.0, elapsed / BeatMs);
            }
        }
        catch (TaskCanceledException) { }
    }

    // Se ejecuta al levantar el dedo del pad
    private async void OnPadReleased(object? sender, EventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.ClassId, out int index))
            return;

        _isPadHeld[index] = false;
        _freeHoldTokens[index]?.Cancel();
        _activeNoteOnPad[index] = null;

        // Detener suavemente instrumentos melódicos al soltar
        if (!_isPercussive[index])
        {
            await FadeOutAndStopAsync(index);
        }

        if (!_isSongPlaying)
        {
            _score += 25;
            ScoreLabel.Text = _score.ToString("D4");
        }

        ResetSinglePadVisual(index);
    }

    private void ResetSinglePadVisual(int index)
    {
        _padFills[index].ScaleY = 0;
        _padBorders[index].Stroke = _idleBorderColors[index];
        _padBorders[index].StrokeThickness = 2;
        _padBorders[index].Scale = 1.0;
        _padBadges[index].Text = $"0{index + 1} · LISTO";
        _padDurations[index].Text = _defaultDurationTexts[index];
        _padDurations[index].TextColor = Color.FromArgb("#6E7A94");
    }

    private void ResetAllPadsVisuals()
    {
        for (int i = 0; i < 6; i++)
        {
            _isPadHeld[i] = false;
            _activeNoteOnPad[i] = null;
            ResetSinglePadVisual(i);
        }
    }

    private async Task FadeOutAndStopAsync(int index)
    {
        var player = _audioPlayers[index];
        if (player == null || !player.IsPlaying)
            return;

        var fadeCts = new CancellationTokenSource();
        _fadeTokens[index] = fadeCts;

        try
        {
            for (double vol = 0.7; vol >= 0.1; vol -= 0.3)
            {
                if (fadeCts.Token.IsCancellationRequested)
                    return;

                player.Volume = vol;
                await Task.Delay(20, fadeCts.Token);
            }

            if (!fadeCts.Token.IsCancellationRequested)
            {
                player.Stop();
                player.Volume = 1.0;
            }
        }
        catch (TaskCanceledException) { }
    }
}