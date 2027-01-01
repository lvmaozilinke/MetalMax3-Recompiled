using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NTRModern;

namespace LibRecomp;

/// <summary>
/// <c>Game</c> is where your project sets up its game and starts it. First register the game and the generated
/// function tables of both CPUs, and then call <see cref="Start"/> once <see cref="IsROMValid"/> says that the
/// player's ROM is stored.
/// </summary>
/// <example>
/// <code>
/// Game.RegisterConfigPath(dataFolder);
/// Game.Register(game);
/// LibRecomp.ARM9.Recomp.RegisterSections(RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
/// LibRecomp.ARM7.Recomp.RegisterSections(RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);
///
/// // The first time around, check the player's ROM and keep a copy of it
/// if (!Game.IsROMValid("mygame"))
/// {
///     Game.SelectROM(romPath, "mygame");
/// }
///
/// Game.Start("mygame", Model.DSLite, settings, ShowError);
/// </code>
/// </example>
public static class Game
{
    private const int HeaderSize = 0x170;
    private const int TitleLength = 12;
    private const int LogoChecksumOffset = 0x15C;
    private const ushort LogoChecksum = 0xCF56;

    private static readonly Dictionary<string, GameEntry> Games = [];
    private static (string GameId, byte[] ROM, string Sha1)? _storedROM;
    private static (string GameId, byte[] ROM, string Sha1)? _runningROM;

    private static string? _configPath;
    private static string? _userPath;
    private static SaveFile? _saveFile;
    private static Thread? _gameThread;
    private static volatile bool _isQuitting;

    /// <summary>The folder where stored ROMs and read-only game assets are kept.</summary>
    public static string ConfigPath => _configPath ?? throw new InvalidOperationException("Call RegisterConfigPath first.");

    /// <summary>The folder where player saves and firmware are kept (defaults to <see cref="ConfigPath"/>).</summary>
    public static string UserPath => _userPath ?? ConfigPath;

    /// <summary>The game that <see cref="Start"/> is running, or null if nothing has been started yet.</summary>
    public static GameEntry? Current { get; private set; }

    /// <summary>
    /// Optional observer for guest code that lands outside the recompiled function set. It is called with the
    /// target address and the reason ("lookup" or "jump") right before the exception is thrown, so a front end
    /// can log the address to a file and feed it back into the xmap.
    /// <para>
    /// Null by default: desktop behaviour is unchanged. See <c>docs/ANDROID_PORT_PLAN.md</c> §9.4.
    /// </para>
    /// </summary>
    public static Action<uint, string>? OnMissingFunction { get; set; }

    internal static void ReportMissingFunction(uint address, string reason)
    {
        try
        {
            OnMissingFunction?.Invoke(address, reason);
        }
        catch
        {
            // A broken observer must never mask the real failure.
        }
    }

    /// <summary>Sets <see cref="ConfigPath"/>. Make sure you call this before anything else.</summary>
    public static void RegisterConfigPath(string path)
    {
        _configPath = path;
    }

    /// <summary>Sets <see cref="UserPath"/> for player saves and firmware. Optional; defaults to <see cref="ConfigPath"/>.</summary>
    public static void RegisterUserPath(string path)
    {
        _userPath = path;
    }

    /// <summary>Adds a game that your project can run.</summary>
    public static void Register(GameEntry game)
    {
        if (!Games.TryAdd(game.GameId, game))
        {
            throw new ArgumentException($"A game with the id {game.GameId} is already registered.", nameof(game));
        }
    }

    /// <summary>
    /// Checks the ROM that the player picked for a game, and keeps a copy of it if it's the right one. The player only
    /// has to do this once, since <see cref="Start"/> uses the copy from then on.
    /// </summary>
    public static ROMValidationError SelectROM(string romPath, string gameId)
    {
        byte[] rom;
        try
        {
            rom = File.ReadAllBytes(romPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ROMValidationError.FailedToOpen;
        }

        var error = Validate(rom, Games[gameId], out string sha1);
        if (error != ROMValidationError.Good)
        {
            return error;
        }

        try
        {
            BackedUpFile.Write(StoredROMPath(gameId), rom);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ROMValidationError.OtherError;
        }

        _storedROM = (gameId, rom, sha1);
        return ROMValidationError.Good;
    }

    /// <summary>Returns <c>true</c> if the right ROM for a game is already stored.</summary>
    public static bool IsROMValid(string gameId)
    {
        return LoadStoredROM(gameId) is not null;
    }

    /// <summary>
    /// Loads a game's stored ROM, save and firmware, and starts running it in the background. If something stops the
    /// game, the player gets told why through <paramref name="showError"/>. Keep in mind that it can be called from
    /// any thread.
    /// </summary>
    /// <param name="gameId">The game to run.</param>
    /// <param name="model">Which DS to run the game on.</param>
    /// <param name="settings">The settings the player entered in the DS's own menu.</param>
    /// <param name="showError">Tells the player that something went wrong.</param>
    /// <returns><c>false</c> if the game couldn't be started. The player has already been told why by then.</returns>
    public static bool Start(string gameId, Model model, UserSettings settings, Action<string> showError, byte[]? state = null,
        Func<byte[],byte[]>? prepareRom = null)
    {
        var game = Games[gameId];
        if (LoadStoredROM(gameId) is not { } rom)
        {
            showError("The stored ROM could not be read. Select the ROM again.");
            return false;
        }

        _runningROM = _storedROM;
        _storedROM = null;
        Current = game;
        var saveFile = new SaveFile(ResolveSavePath(gameId), Path.Combine(UserPath, "saves", $"{gameId}.{model}.firmware"));
        _saveFile = saveFile;
        _isQuitting = false;
        // 进程内重载时会重新 Start：先移除旧订阅，避免同一个帧回调被重复调用。
        Video.FrameFinished -= OnFrameFinished;
        Video.FrameFinished += OnFrameFinished;

        _gameThread = new Thread(Run) { Name = "Game", IsBackground = true };
        _gameThread.Start();
        return true;

        void Run()
        {
            NTRModern.HostTuning.NotifyEmulationThreadStarted();
            try
            {
                Boot.Run(prepareRom?.Invoke(rom) ?? rom, model, game.SaveType, settings, saveFile.Firmware, saveFile.Save, paced: true, state: state);
                saveFile.Flush();
            }
            catch (GameQuit)
            {
            }
            catch (Exception e)
            {
                saveFile.Flush();
                showError(e.ToString());
                Environment.Exit(1);
            }
        }
    }

    /// <summary>
    /// Stops the game at the end of its current frame and writes its save and firmware. Don't forget to call this
    /// before your program exits, otherwise the player can lose their progress.
    /// </summary>
    public static void Quit()
    {
        _isQuitting = true;
        if (_gameThread is { IsAlive: true } && _gameThread.Join(TimeSpan.FromSeconds(1)))
        {
            return;
        }

        _saveFile?.Flush();
    }

    /// <summary>
    /// 停止当前游戏线程，为「进程内读档」让路。成功返回 true 时，旧线程已经完全退出，
    /// 可以立刻再次调用 <see cref="Start"/> 从快照启动；超时则由调用方回退到进程重启。
    /// </summary>
    public static bool StopForReload(int timeoutMs = 3000)
    {
        _isQuitting = true;
        Thread? thread = _gameThread;
        if (thread is { IsAlive: true })
        {
            if (!thread.Join(TimeSpan.FromMilliseconds(timeoutMs)))
            {
                // 没停下来就恢复旧会话运行，让调用方走进程重启的兜底路径。
                _isQuitting = false;
                return false;
            }
        }

        _saveFile?.Flush();
        // GameCard 保持同一只读数组。仅在旧线程退出后复用，显式选择的新 ROM 优先。
        _storedROM ??= _runningROM;
        return true;
    }

    /// <summary>
    /// 可选的活动存档路径。肉鸽模式由宿主指向独立的 saves/roguelike/mm3.sav，
    /// 使存档、导入与导出均不会读写原版 mm3.sav；普通模式必须保持为 null。
    /// </summary>
    public static string? SavePathOverride { get; set; }

    private static string ResolveSavePath(string gameId) =>
        string.IsNullOrWhiteSpace(SavePathOverride)
            ? Path.Combine(UserPath, "saves", $"{gameId}.sav")
            : Path.GetFullPath(SavePathOverride);

    /// <summary>Returns the active battery save path for <paramref name="gameId"/>.</summary>
    public static string GetSavePath(string gameId) => ResolveSavePath(gameId);

    /// <summary>Immediately writes active battery save RAM to disk (preserving <c>.bak</c>).</summary>
    public static bool FlushSave()
    {
        if (_saveFile is null || SaveMemory.Data.Length == 0)
        {
            return false;
        }

        _saveFile.Flush(force: true);
        return true;
    }

    public static string ApplySave(byte[] data, string gameId)
    {
        string targetPath = GetSavePath(gameId);
        BackedUpFile.Write(targetPath, data);
        if (SaveMemory.Data.Length > 0)
        {
            SaveMemory.Load(data);
            SaveMemory.IsModified = false;
        }
        return targetPath;
    }

    /// <summary>Imports a <c>.sav</c> file into the stored save location (backing up any existing save to <c>.bak</c>).</summary>
    public static bool ImportSave(string sourcePath, string gameId, out string message)
    {
        try
        {
            byte[] data = File.ReadAllBytes(sourcePath);
            if (data.Length == 0 || data.Length > 0x20000)
            {
                message = $"Invalid .sav file size ({data.Length} bytes, expected <= 128 KB).";
                return false;
            }

            string targetPath = ApplySave(data, gameId);
            message = targetPath;
            return true;
        }
        catch (Exception e)
        {
            message = e.Message;
            return false;
        }
    }

    /// <summary>Live cartridge data for synchronous read-only inspection on the emulation thread.</summary>
    public static ReadOnlySpan<byte> CurrentSave => SaveMemory.Data;

    /// <summary>Exports current save RAM (or the stored <c>.sav</c> file if idle) to <paramref name="destPath"/>.</summary>
    public static bool ExportSave(string destPath, string gameId, out string message)
    {
        try
        {
            byte[] data;
            if (SaveMemory.Data.Length > 0)
            {
                data = SaveMemory.Data.ToArray();
            }
            else if (BackedUpFile.TryRead(GetSavePath(gameId), contents => contents, out var stored))
            {
                data = stored;
            }
            else
            {
                message = "No save data available to export.";
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destPath))!);
            File.WriteAllBytes(destPath, data);
            message = destPath;
            return true;
        }
        catch (Exception e)
        {
            message = e.Message;
            return false;
        }
    }

    private static void OnFrameFinished(VideoFrame frame)
    {
        _saveFile!.Update();
        if (_isQuitting)
        {
            _saveFile.Flush();
            throw new GameQuit();
        }
    }

    private static string StoredROMPath(string gameId) => Path.Combine(ConfigPath, $"{gameId}.nds");

    private static byte[]? LoadStoredROM(string gameId)
    {
        if (_storedROM is { } stored && stored.GameId == gameId)
        {
            return stored.ROM;
        }

        if (!BackedUpFile.TryRead(StoredROMPath(gameId), contents => contents, out var rom) || Validate(rom, Games[gameId], out string sha1) != ROMValidationError.Good)
        {
            return null;
        }

        _storedROM = (gameId, rom, sha1);
        return rom;
    }

    /// <summary>SHA-1 of the validated bytes waiting for Start, or null if none are cached for this game.</summary>
    public static string? GetValidatedRomHash(string gameId) =>
        _storedROM is { } stored && stored.GameId == gameId ? stored.Sha1 : null;

    private static ROMValidationError Validate(byte[] rom, GameEntry game, out string sha1)
    {
        sha1 = string.Empty;
        if (rom.Length < HeaderSize || BinaryPrimitives.ReadUInt16LittleEndian(rom.AsSpan(LogoChecksumOffset)) != LogoChecksum)
        {
            return ROMValidationError.NotAROM;
        }

        sha1 = Convert.ToHexString(SHA1.HashData(rom));
        if (sha1.Equals(game.ROMHash, StringComparison.OrdinalIgnoreCase))
        {
            return ROMValidationError.Good;
        }

        if (game.AlternateROMHash is { } alternate
            && sha1.Equals(alternate, StringComparison.OrdinalIgnoreCase))
        {
            return ROMValidationError.Good;
        }

        string title = Encoding.ASCII.GetString(rom, 0, TitleLength).TrimEnd('\0');
        return title == game.InternalName ? ROMValidationError.IncorrectVersion : ROMValidationError.IncorrectROM;
    }

    private sealed class GameQuit : Exception;
}
