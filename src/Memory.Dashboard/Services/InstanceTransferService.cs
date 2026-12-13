using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;

namespace Memory.Dashboard.Services;

public enum InstanceTransferSection
{
    SystemSettings,
    Memories,
    UserPreferences
}

public sealed record InstanceTransferExportRequest(
    IReadOnlyList<InstanceTransferSection>? Sections = null,
    string? Passphrase = null);

public sealed record InstanceTransferImportRequest(
    string PackageBase64,
    IReadOnlyList<InstanceTransferSection>? Sections = null,
    string? Passphrase = null,
    bool ForceOverwrite = false);

public sealed record InstanceTransferSectionSummaryResult(
    InstanceTransferSection Section,
    string Label,
    int TotalItems,
    int NewItems,
    int ConflictItems,
    string Summary);

public sealed record InstanceTransferConflictResult(
    InstanceTransferSection Section,
    string Identifier,
    string ExistingTitle,
    string IncomingTitle,
    DateTimeOffset? ExistingUpdatedAt,
    string Description);

public sealed record InstanceTransferDownloadResult(
    string FileName,
    string ContentType,
    string PayloadBase64,
    IReadOnlyList<InstanceTransferSectionSummaryResult> Sections,
    bool Encrypted);

public sealed record InstanceTransferPreviewResult(
    string Namespace,
    bool Encrypted,
    bool RequiresPassphrase,
    IReadOnlyList<InstanceTransferSectionSummaryResult> Sections,
    IReadOnlyList<InstanceTransferConflictResult> Conflicts);

public sealed record InstanceTransferApplyResult(
    IReadOnlyList<InstanceTransferSectionSummaryResult> Sections,
    int AppliedItems,
    int OverwrittenItems);

public interface IInstanceTransferService
{
    Task<InstanceTransferDownloadResult> ExportAsync(InstanceTransferExportRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<InstanceTransferPreviewResult> PreviewImportAsync(InstanceTransferImportRequest request, CancellationToken cancellationToken);
    Task<InstanceTransferApplyResult> ApplyImportAsync(InstanceTransferImportRequest request, CancellationToken cancellationToken);
}

internal sealed class InstanceTransferValidationException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class InstanceTransferService(
    IInstanceSettingsService instanceSettingsService,
    IContextHubApiClient apiClient) : IInstanceTransferService
{
    private const int TransferFormatVersion = 1;
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int UserPreferenceLimit = 2048;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public async Task<InstanceTransferDownloadResult> ExportAsync(InstanceTransferExportRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var selectedSections = ResolveAccountExportSections(request.Sections);
        var snapshot = await instanceSettingsService.GetSnapshotAsync(cancellationToken);
        var summaries = new List<InstanceTransferSectionSummaryResult>(selectedSections.Count);
        string? memoryPackageBase64 = null;
        IReadOnlyList<ExportedUserPreference>? userPreferences = null;

        if (selectedSections.Contains(InstanceTransferSection.Memories))
        {
            var memoryExport = await apiClient.ExportMemoriesAsync(new MemoryExportRequest(Passphrase: null), account, cancellationToken);
            memoryPackageBase64 = memoryExport.PayloadBase64;
            summaries.Add(BuildSummary(
                InstanceTransferSection.Memories,
                memoryExport.ItemCount,
                memoryExport.ItemCount,
                0,
                memoryExport.ItemCount == 0 ? T("未包含任何記憶資料。", "No memories included.") : T($"包含 {memoryExport.ItemCount} 筆記憶資料。", $"Memories included: {memoryExport.ItemCount}.")));
        }

        if (selectedSections.Contains(InstanceTransferSection.UserPreferences))
        {
            var exportedPreferences = await apiClient.ExportPreferencesAsync(UserPreferenceLimit, account, cancellationToken);
            userPreferences = exportedPreferences
                .Select(preference => new ExportedUserPreference(
                    preference.Key,
                    preference.Kind,
                    preference.Title,
                    preference.Content,
                    preference.Rationale,
                    preference.Tags,
                    preference.Importance,
                    preference.Confidence,
                    preference.Status))
                .ToArray();

            summaries.Add(BuildSummary(
                InstanceTransferSection.UserPreferences,
                userPreferences.Count,
                userPreferences.Count,
                0,
                userPreferences.Count == 0 ? T("未包含任何使用者偏好。", "No preferences included.") : T($"包含 {userPreferences.Count} 筆使用者偏好。", $"Preferences included: {userPreferences.Count}.")));
        }

        var bundle = new InstanceTransferBundle(
            TransferFormatVersion,
            snapshot.Namespace,
            DateTimeOffset.UtcNow,
            selectedSections,
            null,
            memoryPackageBase64,
            userPreferences);

        var bundleJson = JsonSerializer.Serialize(bundle, JsonOptions);
        var package = CreatePackage(bundleJson, request.Passphrase);
        var packageJson = JsonSerializer.Serialize(package, JsonOptions);

        return new InstanceTransferDownloadResult(
            BuildFileName(package.Encrypted),
            "application/json",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(packageJson)),
            summaries,
            package.Encrypted);
    }

    public async Task<InstanceTransferPreviewResult> PreviewImportAsync(InstanceTransferImportRequest request, CancellationToken cancellationToken)
    {
        var parsed = ParseBundle(request.PackageBase64, request.Passphrase);
        var selectedSections = ResolveImportSections(parsed.Bundle, request.Sections);
        return await BuildPreviewAsync(parsed, selectedSections, cancellationToken);
    }

    public async Task<InstanceTransferApplyResult> ApplyImportAsync(InstanceTransferImportRequest request, CancellationToken cancellationToken)
    {
        var parsed = ParseBundle(request.PackageBase64, request.Passphrase);
        var selectedSections = ResolveImportSections(parsed.Bundle, request.Sections);
        var preview = await BuildPreviewAsync(parsed, selectedSections, cancellationToken);

        var conflictCount = preview.Sections.Sum(section => section.ConflictItems);
        if (conflictCount > 0 && !request.ForceOverwrite)
        {
            throw new InstanceTransferValidationException(T("匯入內容包含既有設定或同鍵值資料，請先預覽並確認覆蓋。", "This import will replace existing items. Preview the conflicts and confirm the overwrite."));
        }

        var appliedItems = 0;
        var overwrittenItems = 0;
        foreach (var section in selectedSections)
        {
            switch (section)
            {
                case InstanceTransferSection.SystemSettings:
                    var systemSettings = parsed.Bundle.SystemSettings
                        ?? throw new InstanceTransferValidationException(T("匯入套件不包含系統設定。", "The package does not include instance settings."));
                    await instanceSettingsService.UpdateAsync(
                        new InstanceSettingsUpdateRequest(
                            systemSettings.Behavior,
                            new InstanceDashboardAuthUpdateRequest(
                                systemSettings.DashboardAuth.AdminUsername,
                                null,
                                null,
                                systemSettings.DashboardAuth.SessionTimeoutMinutes)),
                        "dashboard-transfer",
                        cancellationToken);
                    appliedItems += 1;
                    overwrittenItems += 1;
                    break;

                case InstanceTransferSection.Memories:
                    if (string.IsNullOrWhiteSpace(parsed.Bundle.MemoryPackageBase64))
                    {
                        throw new InstanceTransferValidationException(T("匯入套件不包含記憶資料。", "The package does not include memories."));
                    }

                    var memoryResult = await apiClient.ApplyMemoryImportAsync(
                        new MemoryImportRequest(
                            parsed.Bundle.MemoryPackageBase64,
                            Passphrase: null,
                            ForceOverwrite: preview.Sections.First(summary => summary.Section == InstanceTransferSection.Memories).ConflictItems > 0),
                        cancellationToken);
                    appliedItems += memoryResult.ImportedItems;
                    overwrittenItems += memoryResult.OverwrittenItems;
                    break;

                case InstanceTransferSection.UserPreferences:
                    var preferences = parsed.Bundle.UserPreferences
                        ?? throw new InstanceTransferValidationException(T("匯入套件不包含使用者偏好。", "The package does not include preferences."));

                    foreach (var preference in preferences)
                    {
                        var upserted = await apiClient.UpsertPreferenceAsync(
                            new UserPreferenceUpsertRequest(
                                preference.Key,
                                preference.Kind,
                                preference.Title,
                                preference.Content,
                                preference.Rationale,
                                preference.Tags,
                                preference.Importance,
                                preference.Confidence),
                            cancellationToken);

                        if (preference.Status == MemoryStatus.Archived)
                        {
                            await apiClient.ArchivePreferenceAsync(upserted.Id, archived: true, cancellationToken);
                        }
                    }

                    appliedItems += preferences.Count;
                    overwrittenItems += preview.Sections.First(summary => summary.Section == InstanceTransferSection.UserPreferences).ConflictItems;
                    break;
            }
        }

        return new InstanceTransferApplyResult(
            preview.Sections,
            appliedItems,
            overwrittenItems);
    }

    private async Task<InstanceTransferPreviewResult> BuildPreviewAsync(
        ParsedBundle parsed,
        IReadOnlyList<InstanceTransferSection> selectedSections,
        CancellationToken cancellationToken)
    {
        var summaries = new List<InstanceTransferSectionSummaryResult>(selectedSections.Count);
        var conflicts = new List<InstanceTransferConflictResult>();

        if (selectedSections.Contains(InstanceTransferSection.SystemSettings))
        {
            var settings = parsed.Bundle.SystemSettings
                ?? throw new InstanceTransferValidationException(T("匯入套件不包含系統設定。", "The package does not include instance settings."));
            var overwriteSummary = T(
                $"套用匯入會將管理介面帳號改為 '{settings.DashboardAuth.AdminUsername}'，並覆寫工作階段時限與行為設定。",
                $"Applying the import changes the Dashboard username to '{settings.DashboardAuth.AdminUsername}' and overwrites session and behavior settings.");
            summaries.Add(BuildSummary(InstanceTransferSection.SystemSettings, 1, 0, 1, overwriteSummary));
            conflicts.Add(new InstanceTransferConflictResult(
                InstanceTransferSection.SystemSettings,
                "instance-settings",
                T("目前執行個體設定", "Current instance settings"),
                T("匯入的執行個體設定", "Incoming instance settings"),
                null,
                T("系統設定屬於覆蓋式匯入，套用後會取代目前的可匯出設定值。", "Import replaces the current values of the exportable settings.") + " " + overwriteSummary));
        }

        if (selectedSections.Contains(InstanceTransferSection.Memories))
        {
            if (string.IsNullOrWhiteSpace(parsed.Bundle.MemoryPackageBase64))
            {
                throw new InstanceTransferValidationException(T("匯入套件不包含記憶資料。", "The package does not include memories."));
            }

            var memoryPreview = await apiClient.PreviewMemoryImportAsync(
                new MemoryImportRequest(parsed.Bundle.MemoryPackageBase64, Passphrase: null),
                cancellationToken);

            summaries.Add(BuildSummary(
                InstanceTransferSection.Memories,
                memoryPreview.TotalItems,
                memoryPreview.NewItems,
                memoryPreview.ConflictItems,
                memoryPreview.ConflictItems == 0
                    ? T($"可新增 {memoryPreview.NewItems} 筆記憶資料。", $"New memories: {memoryPreview.NewItems}.")
                    : T($"會覆蓋 {memoryPreview.ConflictItems} 筆既有 externalKey。", $"Memories to overwrite: {memoryPreview.ConflictItems}.")));

            conflicts.AddRange(memoryPreview.Conflicts.Select(conflict => new InstanceTransferConflictResult(
                InstanceTransferSection.Memories,
                $"{conflict.ProjectId}/{conflict.ExternalKey}",
                conflict.ExistingTitle,
                conflict.IncomingTitle,
                conflict.ExistingUpdatedAt,
                T("記憶資料的 externalKey 已存在，套用後會覆蓋該筆內容。", "An existing memory has the same external key. If applied, the import replaces its content."))));
        }

        if (selectedSections.Contains(InstanceTransferSection.UserPreferences))
        {
            var preferences = parsed.Bundle.UserPreferences
                ?? throw new InstanceTransferValidationException(T("匯入套件不包含使用者偏好。", "The package does not include preferences."));
            var existing = await apiClient.GetPreferencesAsync(null, includeArchived: true, limit: UserPreferenceLimit, cancellationToken);
            var existingByKey = existing.ToDictionary(
                preference => NormalizePreferenceKey(preference.Key),
                StringComparer.OrdinalIgnoreCase);

            var conflictCount = 0;
            foreach (var preference in preferences)
            {
                if (!existingByKey.TryGetValue(NormalizePreferenceKey(preference.Key), out var matched))
                {
                    continue;
                }

                conflictCount++;
                conflicts.Add(new InstanceTransferConflictResult(
                    InstanceTransferSection.UserPreferences,
                    preference.Key,
                    matched.Title,
                    preference.Title,
                    matched.UpdatedAt,
                    T("使用者偏好以鍵值識別；套用匯入後，會覆蓋鍵值相同的既有偏好。", "An existing preference has the same key. If applied, the import replaces that preference.")));
            }

            summaries.Add(BuildSummary(
                InstanceTransferSection.UserPreferences,
                preferences.Count,
                preferences.Count - conflictCount,
                conflictCount,
                conflictCount == 0
                    ? T($"可新增 {preferences.Count} 筆使用者偏好。", $"New preferences: {preferences.Count}.")
                    : T($"會覆蓋 {conflictCount} 筆同 key 的既有偏好。", $"Preferences to overwrite: {conflictCount}.")));
        }

        return new InstanceTransferPreviewResult(
            parsed.Bundle.Namespace,
            parsed.Package.Encrypted,
            parsed.Package.Encrypted,
            summaries,
            conflicts
                .OrderBy(conflict => conflict.Section)
                .ThenBy(conflict => conflict.Identifier, StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    private static IReadOnlyList<InstanceTransferSection> ResolveAccountExportSections(IReadOnlyList<InstanceTransferSection>? sections)
    {
        var resolved = (sections ?? Array.Empty<InstanceTransferSection>())
            .Distinct()
            .ToArray();

        if (resolved.Any(section => section is not (InstanceTransferSection.Memories or InstanceTransferSection.UserPreferences)))
            throw new InstanceTransferValidationException(T("帳號匯出僅包含記憶資料與使用者偏好。", "Account exports include only memories and preferences."));

        return resolved.Length == 0 ? [InstanceTransferSection.Memories, InstanceTransferSection.UserPreferences] : resolved;
    }

    private static IReadOnlyList<InstanceTransferSection> ResolveImportSections(
        InstanceTransferBundle bundle,
        IReadOnlyList<InstanceTransferSection>? requestedSections)
    {
        var available = bundle.Sections
            .Distinct()
            .ToArray();
        var selected = requestedSections is { Count: > 0 } ? requestedSections.Distinct().ToArray() : available;
        var missing = selected
            .Where(section => !available.Contains(section))
            .ToArray();

        if (missing.Length > 0)
        {
            var labels = string.Join(T("、", ", "), missing.Select(GetSectionLabel));
            throw new InstanceTransferValidationException(T($"匯入套件不包含以下項目：{labels}。", $"The package is missing these sections: {labels}."));
        }

        return selected;
    }

    private static ParsedBundle ParseBundle(string packageBase64, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(packageBase64))
        {
            throw new InstanceTransferValidationException(T("匯入套件內容不可為空。", "Select an import package with content."));
        }

        MemoryTransferPackage package;
        try
        {
            var packageJson = Encoding.UTF8.GetString(Convert.FromBase64String(packageBase64));
            package = JsonSerializer.Deserialize<MemoryTransferPackage>(packageJson, JsonOptions)
                ?? throw new InstanceTransferValidationException(T("匯入套件格式無效。", "The package format is invalid."));
        }
        catch (FormatException ex)
        {
            throw new InstanceTransferValidationException(T("匯入套件不是有效的 Base64 內容。", "The package is not valid Base64."), ex);
        }
        catch (JsonException ex)
        {
            throw new InstanceTransferValidationException(T("匯入套件不是有效的 JSON。", "The package is not valid JSON."), ex);
        }

        if (package.Version != TransferFormatVersion)
        {
            throw new InstanceTransferValidationException(T($"不支援的匯入套件版本 '{package.Version}'。", $"Package version '{package.Version}' is unsupported."));
        }

        if (!string.Equals(package.Format, "contexthub-instance-transfer", StringComparison.Ordinal))
        {
            throw new InstanceTransferValidationException(T("不支援的匯入套件格式。", "The package format is unsupported."));
        }

        var payloadJson = package.Encrypted
            ? Decrypt(package, passphrase)
            : DecodeUtf8(package.PayloadBase64);

        try
        {
            var bundle = JsonSerializer.Deserialize<InstanceTransferBundle>(payloadJson, JsonOptions)
                ?? throw new InstanceTransferValidationException(T("匯入套件內容為空。", "The package has no content."));
            return new ParsedBundle(package, bundle);
        }
        catch (JsonException ex)
        {
            throw new InstanceTransferValidationException(T("匯入套件內容格式無效。", "The package content has an invalid format."), ex);
        }
    }

    private static MemoryTransferPackage CreatePackage(string bundleJson, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
        {
            return new MemoryTransferPackage(
                TransferFormatVersion,
                "contexthub-instance-transfer",
                false,
                "none",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(bundleJson)),
                null,
                null);
        }

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        var plaintext = Encoding.UTF8.GetBytes(bundleJson);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }

        var payload = new byte[ciphertext.Length + tag.Length];
        Buffer.BlockCopy(ciphertext, 0, payload, 0, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, payload, ciphertext.Length, tag.Length);

        return new MemoryTransferPackage(
            TransferFormatVersion,
            "contexthub-instance-transfer",
            true,
            "AES-256-GCM",
            Convert.ToBase64String(payload),
            Convert.ToBase64String(salt),
            Convert.ToBase64String(nonce));
    }

    private static string Decrypt(MemoryTransferPackage package, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
        {
            throw new InstanceTransferValidationException(T("此匯入套件已加密，請提供匯入密碼。", "Enter the import passphrase for this encrypted package."));
        }

        if (string.IsNullOrWhiteSpace(package.SaltBase64) || string.IsNullOrWhiteSpace(package.NonceBase64))
        {
            throw new InstanceTransferValidationException(T("加密匯入套件缺少必要 metadata。", "The encrypted package is missing required metadata."));
        }

        byte[] payload;
        byte[] salt;
        byte[] nonce;
        try
        {
            payload = Convert.FromBase64String(package.PayloadBase64);
            salt = Convert.FromBase64String(package.SaltBase64);
            nonce = Convert.FromBase64String(package.NonceBase64);
        }
        catch (FormatException ex)
        {
            throw new InstanceTransferValidationException(T("加密匯入套件內容無效。", "The encrypted package content is invalid."), ex);
        }

        if (payload.Length < TagSize || nonce.Length != NonceSize)
        {
            throw new InstanceTransferValidationException(T("加密匯入套件內容無效。", "The encrypted package content is invalid."));
        }

        var ciphertext = payload[..^TagSize];
        var tag = payload[^TagSize..];
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException ex)
        {
            throw new InstanceTransferValidationException(T("匯入密碼錯誤，或套件內容已損毀。", "The import passphrase is incorrect or the package is damaged."), ex);
        }
    }

    private static string DecodeUtf8(string payloadBase64)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(payloadBase64));
        }
        catch (FormatException ex)
        {
            throw new InstanceTransferValidationException(T("匯入套件內容不是有效的 Base64。", "The package content is not valid Base64."), ex);
        }
    }

    private static string BuildFileName(bool encrypted)
        => $"contexthub-instance-transfer_{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}_{(encrypted ? "encrypted" : "plain")}.json";

    private static string T(string zh, string en) => DashboardLanguage.Text(zh, en);

    private static string GetSectionLabel(InstanceTransferSection section)
        => section switch
        {
            InstanceTransferSection.SystemSettings => T("系統設定", "Instance Settings"),
            InstanceTransferSection.Memories => T("記憶資料", "Memories"),
            InstanceTransferSection.UserPreferences => T("使用者偏好", "Preferences"),
            _ => section.ToString()
        };

    private static InstanceTransferSectionSummaryResult BuildSummary(
        InstanceTransferSection section,
        int totalItems,
        int newItems,
        int conflictItems,
        string summary)
        => new(
            section,
            GetSectionLabel(section),
            totalItems,
            newItems,
            conflictItems,
            summary);

    private static string NormalizePreferenceKey(string key)
        => key.Trim().ToLowerInvariant();

    private sealed record ParsedBundle(
        MemoryTransferPackage Package,
        InstanceTransferBundle Bundle);

    private sealed record InstanceTransferBundle(
        int Version,
        string Namespace,
        DateTimeOffset ExportedAtUtc,
        IReadOnlyList<InstanceTransferSection> Sections,
        ExportedSystemSettings? SystemSettings,
        string? MemoryPackageBase64,
        IReadOnlyList<ExportedUserPreference>? UserPreferences);

    private sealed record ExportedSystemSettings(
        InstanceBehaviorSettingsUpdateRequest Behavior,
        ExportedDashboardAuthSettings DashboardAuth);

    private sealed record ExportedDashboardAuthSettings(
        string AdminUsername,
        int SessionTimeoutMinutes);

    private sealed record ExportedUserPreference(
        string Key,
        UserPreferenceKind Kind,
        string Title,
        string Content,
        string Rationale,
        IReadOnlyList<string> Tags,
        decimal Importance,
        decimal Confidence,
        MemoryStatus Status);

    private sealed record MemoryTransferPackage(
        int Version,
        string Format,
        bool Encrypted,
        string Algorithm,
        string PayloadBase64,
        string? SaltBase64,
        string? NonceBase64);
}
