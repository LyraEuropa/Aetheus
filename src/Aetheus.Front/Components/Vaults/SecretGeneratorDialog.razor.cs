// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Vaults;

/// <summary>R-37: generates a secret value from chosen options (length, character sets or an encoding), previews it,
/// and answers it when the user presses « Utiliser ». The value is drawn by <see cref="VaultSecretGenerator"/>
/// (<c>RandomNumberGenerator</c>, no modulo bias); this dialog only gathers the options.</summary>
public partial class SecretGeneratorDialog
{
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    private VaultSecretFormat _format = VaultSecretFormat.Characters;
    private int _length = VaultSecretGenerationOptions.DefaultLength;
    private bool _lowercase = true;
    private bool _uppercase = true;
    private bool _digits = true;
    private bool _symbols;
    private string _preview = string.Empty;

    protected override void OnInitialized() => Regenerate();

    private VaultSecretCharacterSets Sets =>
        (_lowercase ? VaultSecretCharacterSets.Lowercase : 0)
        | (_uppercase ? VaultSecretCharacterSets.Uppercase : 0)
        | (_digits ? VaultSecretCharacterSets.Digits : 0)
        | (_symbols ? VaultSecretCharacterSets.Symbols : 0);

    private VaultSecretGenerationOptions Options => new(_format, _length, Sets);

    private VaultSecretGenerationError? Problem => Options.Validate();

    private IReadOnlyList<LyraOption<VaultSecretFormat>> FormatOptions =>
    [
        new(VaultSecretFormat.Characters, L["SecretGeneratorFormatCharacters"].Value),
        new(VaultSecretFormat.Hexadecimal, L["SecretGeneratorFormatHexadecimal"].Value),
        new(VaultSecretFormat.Base64, L["SecretGeneratorFormatBase64"].Value),
        new(VaultSecretFormat.Base64Url, L["SecretGeneratorFormatBase64Url"].Value)
    ];

    /// <summary>R-100: the base64 formats count random bytes, the others characters; the label says which.</summary>
    private string LengthLabel => L[Options.LengthIsBytes ? "SecretGeneratorLengthBytes" : "SecretGeneratorLength"].Value;

    /// <summary>Says what a length counts: characters, hexadecimal included (two per byte); the base64 formats count
    /// random bytes and say how many characters they encode to (<see cref="VaultSecretGenerationOptions.EffectiveLength"/>).</summary>
    private string LengthHelp => string.Format(
        L[_format switch
        {
            VaultSecretFormat.Hexadecimal => "SecretGeneratorLengthHelpHex",
            VaultSecretFormat.Base64 => "SecretGeneratorLengthHelpBase64",
            VaultSecretFormat.Base64Url => "SecretGeneratorLengthHelpBase64Url",
            _ => "SecretGeneratorLengthHelp"
        }].Value,
        VaultSecretGenerationOptions.MinLength, VaultSecretGenerationOptions.MaxLength);

    private string? ProblemText => Problem switch
    {
        VaultSecretGenerationError.NoCharacterSet => L["SecretGeneratorNoCharacterSet"].Value,
        VaultSecretGenerationError.LengthOutOfRange => string.Format(
            L["SecretGeneratorLengthOutOfRange"].Value, VaultSecretGenerationOptions.MinLength, VaultSecretGenerationOptions.MaxLength),
        VaultSecretGenerationError.UnknownFormat => L["SecretGeneratorUnknownFormat"].Value,
        _ => null
    };

    /// <summary>Draws a new preview; an invalid combination has none, so « Utiliser » stays disabled.</summary>
    private void Regenerate() => _preview = Problem is null ? VaultSecretGenerator.Generate(Options) : string.Empty;

    private void Use()
    {
        if (!string.IsNullOrEmpty(_preview)) Dialog.Close(_preview);
    }

    /// <summary>Opens the dialog; the generated value, or null when the user left without using one.</summary>
    internal static async Task<string?> OpenAsync(LyraDialogService dialog, IStringLocalizer<AppStrings> localizer)
    {
        var result = await dialog.OpenAsync<SecretGeneratorDialog>(
            localizer["SecretGeneratorTitle"].Value,
            new Dictionary<string, object?>(),
            new LyraDialogOptions { Width = "520px", AutoFocusFirstElement = false });
        return result as string;
    }
}
