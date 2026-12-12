using Floruna.SharedKernel;

namespace Floruna.Domain.Loyalty;

/// <summary>Nível do programa. Requisitos CONJUNTIVOS (todos precisam ser cumpridos).</summary>
public sealed record LoyaltyTier(string Key, string Name, int MinOrders, int MinFlowerKinds, long MinSpent, decimal DiscountPercent, bool FreeShipping);

public sealed record TierMissing(int Orders, int FlowerKinds, long Spent);

/// <param name="Progress">Fração 0–1 até o próximo nível, pelo requisito MAIS ATRASADO.</param>
public sealed record TierProgress(LoyaltyTier? Current, LoyaltyTier? Next, decimal Progress, TierMissing Missing);

/// <summary>Resolve o nível a partir do histórico. Função pura (mesmo algoritmo do Nest).</summary>
public static class LoyaltyTiers
{
    /// <summary>Os níveis padrão do Floruna (mesmos do Nest).</summary>
    public static readonly IReadOnlyList<LoyaltyTier> Defaults =
    [
        new("semente", "Semente", 1, 0, 0, 0, false),
        new("broto", "Broto", 3, 0, 0, 5, false),
        new("jardineiro", "Jardineiro Aprendiz", 5, 3, 50_000, 8, true),
        new("florista_vip", "Florista VIP", 8, 4, 100_000, 12, true),
        new("jardim_eterno", "Jardim Eterno", 15, 6, 300_000, 15, true),
    ];

    /// <summary>
    /// O cliente ocupa o ÚLTIMO nível (na ordem da lista) cujos requisitos cumpre
    /// inteiramente; o próximo é o PRIMEIRO que ainda não cumpre. O progresso mostrado
    /// é o do requisito mais atrasado: prometer "90%" quando falta metade do valor gasto
    /// é a forma mais rápida de perder a confiança do cliente.
    /// </summary>
    public static TierProgress Progress(IReadOnlyList<LoyaltyTier> tiers, int orders, int flowerKinds, long spent)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        var current = tiers.LastOrDefault(Meets);
        var next = tiers.FirstOrDefault(t => !Meets(t));
        if (next is null)
        {
            return new TierProgress(current, null, 1, new TierMissing(0, 0, 0));
        }

        var missing = new TierMissing(Math.Max(0, next.MinOrders - orders), Math.Max(0, next.MinFlowerKinds - flowerKinds), Math.Max(0, next.MinSpent - spent));
        var progress = Math.Min(Ratio(orders, next.MinOrders), Math.Min(Ratio(flowerKinds, next.MinFlowerKinds), Ratio(spent, next.MinSpent)));
        return new TierProgress(current, next, progress, missing);

        bool Meets(LoyaltyTier t) => orders >= t.MinOrders && flowerKinds >= t.MinFlowerKinds && spent >= t.MinSpent;
    }

    private static decimal Ratio(long value, long target) => target <= 0 ? 1 : Math.Clamp((decimal)value / target, 0, 1);
}

/// <summary>
/// Programa de fidelidade da loja (cashback + níveis). Desligado por padrão: cashback é
/// PASSIVO financeiro da loja, e ligar é uma decisão consciente (e de plano: Pro em diante).
/// </summary>
/// <summary>Moeda do razão: cashback em CENTAVOS, pontos inteiros.</summary>
public enum LoyaltyCurrency
{
    Cashback,
    Points,
}

/// <summary>Cashback diferente por categoria (buquês 5%, eventos 0%...).</summary>
public sealed record CategoryCashback(string CategoryId, decimal Percent);

/// <summary>Pontos por avaliação aprovada, conforme o esforço do cliente (tabela do Nest).</summary>
public sealed record ReviewPointsTable(int RatingOnly, int WithText, int WithLongText, int WithPhoto, int WithPhotoAndLongText, int LongTextMinLength)
{
    public static ReviewPointsTable Default => new(0, 50, 100, 150, 200, 100);

    public int PointsFor(int textLength, bool hasPhoto)
    {
        var isLong = textLength >= LongTextMinLength;
        if (hasPhoto && isLong)
        {
            return WithPhotoAndLongText;
        }

        if (hasPhoto)
        {
            return WithPhoto;
        }

        if (isLong)
        {
            return WithLongText;
        }

        return textLength > 0 ? WithText : RatingOnly;
    }
}

/// <summary>Réguas de cupom automático. Todo percentual nasce em 0 = desligado (decisão explícita do lojista).</summary>
public sealed record CouponAutomation(
    int AbandonedCartPercent, int AbandonedCartValidDays, int WinBackPercent, int WinBackAfterDays, int WinBackValidDays,
    int OccasionPercent, int OccasionReminderDays, int OccasionValidDays)
{
    public static CouponAutomation Default => new(0, 3, 0, 60, 15, 0, 7, 14);
}

/// <summary>Pontos, indicação, cashback por categoria e automações (o resto do programa do Nest).</summary>
public sealed record LoyaltyProgramExtras(
    bool RequireOptIn, int PointsPerBrl, int PointCentsValue, long PointsMinRedemption, int PointsExpiryDays, ReviewPointsTable ReviewPoints,
    int ReferralPoints, int ReferralInviteePercent, IReadOnlyList<CategoryCashback> CashbackByCategory, CouponAutomation Automation);

public sealed class LoyaltyProgram : Entity<Guid>, ITenantOwned
{
    public const int MaxCashbackShareAllowed = 90;

    private LoyaltyProgram()
        : base(Guid.Empty)
    {
        Tiers = [];
        CashbackByCategory = [];
    }

    private LoyaltyProgram(TenantId tenantId)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Tiers = [.. LoyaltyTiers.Defaults];
        CashbackByCategory = [];
        RequireOptIn = true;
        PointsPerBrl = 1;
        PointCentsValue = 1;
        PointsMinRedemption = 500;
        PointsExpiryDays = 365;
        ApplyReviewPoints(ReviewPointsTable.Default);
        ReferralPoints = 300;
        ReferralInviteePercent = 10;
        ApplyAutomation(CouponAutomation.Default);
        CashbackPercent = 5;
        CashbackMinRedemption = 500;
        CashbackExpiryDays = 365;
        MaxTotalDiscountPercent = 30;
        MaxCashbackPercentOfOrder = 50;
        Stacking = StackingMode.BestOf;
    }

    public TenantId TenantId { get; private set; }

    public bool Enabled { get; private set; }

    public decimal CashbackPercent { get; private set; }

    public long CashbackMinRedemption { get; private set; }

    public int CashbackExpiryDays { get; private set; }

    public StackingMode Stacking { get; private set; }

    public int MaxTotalDiscountPercent { get; private set; }

    public int MaxCashbackPercentOfOrder { get; private set; }

    public bool AllowCashbackWithCoupon { get; private set; }

    public List<LoyaltyTier> Tiers { get; private set; }

    /// <summary>Exige o aceite do titular antes de acumular (LGPD: o programa guarda histórico de ocasião). Padrão: ligado.</summary>
    public bool RequireOptIn { get; private set; }

    /// <summary>Pontos por real de mercadoria paga (sem frete nem taxa).</summary>
    public int PointsPerBrl { get; private set; }

    /// <summary>Quanto vale 1 ponto, em centavos.</summary>
    public int PointCentsValue { get; private set; }

    public long PointsMinRedemption { get; private set; }

    /// <summary>Validade dos pontos em dias; 0 = não expiram.</summary>
    public int PointsExpiryDays { get; private set; }

    public int ReviewRatingOnlyPoints { get; private set; }

    public int ReviewWithTextPoints { get; private set; }

    public int ReviewWithLongTextPoints { get; private set; }

    public int ReviewWithPhotoPoints { get; private set; }

    public int ReviewWithPhotoAndLongTextPoints { get; private set; }

    public int ReviewLongTextMinLength { get; private set; }

    /// <summary>Pontos para quem indica (configuração do contrato; o Nest também não credita ainda).</summary>
    public int ReferralPoints { get; private set; }

    public int ReferralInviteePercent { get; private set; }

    public List<CategoryCashback> CashbackByCategory { get; private set; }

    public int AbandonedCartPercent { get; private set; }

    public int AbandonedCartValidDays { get; private set; }

    public int WinBackPercent { get; private set; }

    public int WinBackAfterDays { get; private set; }

    public int WinBackValidDays { get; private set; }

    public int OccasionPercent { get; private set; }

    public int OccasionReminderDays { get; private set; }

    public int OccasionValidDays { get; private set; }

    public ReviewPointsTable ReviewPoints => new(
        ReviewRatingOnlyPoints, ReviewWithTextPoints, ReviewWithLongTextPoints, ReviewWithPhotoPoints, ReviewWithPhotoAndLongTextPoints, ReviewLongTextMinLength);

    public CouponAutomation Automation => new(
        AbandonedCartPercent, AbandonedCartValidDays, WinBackPercent, WinBackAfterDays, WinBackValidDays, OccasionPercent, OccasionReminderDays, OccasionValidDays);

    public LoyaltyProgramExtras Extras => new(
        RequireOptIn, PointsPerBrl, PointCentsValue, PointsMinRedemption, PointsExpiryDays, ReviewPoints, ReferralPoints, ReferralInviteePercent,
        [.. CashbackByCategory], Automation);

    public static LoyaltyProgram DefaultFor(TenantId tenantId) => new(tenantId);

    public DiscountRules Rules => new(Stacking, MaxTotalDiscountPercent, MaxCashbackPercentOfOrder, AllowCashbackWithCoupon, CashbackMinRedemption);

    /// <summary>Quem pode acumular (e usar benefícios): programa ligado e, se exigido, titular que aderiu.</summary>
    public bool CanAccrue(LoyaltyAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return Enabled && (!RequireOptIn || account.OptInAt is not null);
    }

    /// <summary>Percentual de cashback de uma categoria (exceção da categoria, senão o padrão).</summary>
    public decimal CashbackPercentFor(string? categoryId) =>
        string.IsNullOrEmpty(categoryId) ? CashbackPercent : CashbackByCategory.FirstOrDefault(c => c.CategoryId == categoryId)?.Percent ?? CashbackPercent;

    /// <summary>Vencimento de um lote de cashback criado agora; null quando não expira (0 dias).</summary>
    public DateTimeOffset? CashbackExpiry(DateTimeOffset now) => CashbackExpiryDays > 0 ? now.AddDays(CashbackExpiryDays) : null;

    public DateTimeOffset? PointsExpiry(DateTimeOffset now) => PointsExpiryDays > 0 ? now.AddDays(PointsExpiryDays) : null;

    public Result Update(LoyaltyProgramSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.CashbackPercent is < 0 or > 100 || spec.MaxTotalDiscountPercent is < 0 or > 100 || spec.CashbackExpiryDays is < 0 or > 3650)
        {
            return Error.Validation("VALIDATION_ERROR", "Parâmetros do programa fora dos limites.");
        }

        // RN-34: o cashback nunca pode quitar 100% (PIX de R$ 0,00 é cobrança inválida).
        if (spec.MaxCashbackPercentOfOrder is < 0 or > MaxCashbackShareAllowed)
        {
            return Error.Validation("VALIDATION_ERROR", $"O cashback pode quitar no máximo {MaxCashbackShareAllowed}% do pedido.");
        }

        if (spec.Tiers.Select(t => t.Key).Distinct(StringComparer.Ordinal).Count() != spec.Tiers.Count || spec.Tiers.Any(t => t.DiscountPercent is < 0 or > 50))
        {
            return Error.Validation("VALIDATION_ERROR", "Níveis inválidos: chaves repetidas ou desconto acima de 50%.");
        }

        if (spec.Extras is { } extras && ValidateExtras(extras) is { } invalid)
        {
            return invalid;
        }

        (Enabled, CashbackPercent, CashbackMinRedemption, CashbackExpiryDays) = (spec.Enabled, spec.CashbackPercent, spec.CashbackMinRedemption, spec.CashbackExpiryDays);
        (Stacking, MaxTotalDiscountPercent, MaxCashbackPercentOfOrder, AllowCashbackWithCoupon) = (spec.Stacking, spec.MaxTotalDiscountPercent, spec.MaxCashbackPercentOfOrder, spec.AllowCashbackWithCoupon);
        Tiers = [.. spec.Tiers];
        if (spec.Extras is { } e)
        {
            (RequireOptIn, PointsPerBrl, PointCentsValue, PointsMinRedemption, PointsExpiryDays) = (e.RequireOptIn, e.PointsPerBrl, e.PointCentsValue, e.PointsMinRedemption, e.PointsExpiryDays);
            (ReferralPoints, ReferralInviteePercent) = (e.ReferralPoints, e.ReferralInviteePercent);
            CashbackByCategory = [.. e.CashbackByCategory.Select(c => c with { CategoryId = c.CategoryId.Trim() })];
            ApplyReviewPoints(e.ReviewPoints);
            ApplyAutomation(e.Automation);
        }

        return Result.Success();
    }

    /// <summary>Limites do DTO do Nest.</summary>
    private static Error? ValidateExtras(LoyaltyProgramExtras e)
    {
        var r = e.ReviewPoints;
        var a = e.Automation;
        var ok = e.PointsPerBrl is >= 0 and <= 100 && e.PointCentsValue is >= 0 and <= 100 && e.PointsMinRedemption is >= 0 and <= 1_000_000
            && e.PointsExpiryDays is >= 0 and <= 3650 && e.ReferralPoints is >= 0 and <= 100_000 && e.ReferralInviteePercent is >= 0 and <= 100
            && new[] { r.RatingOnly, r.WithText, r.WithLongText, r.WithPhoto, r.WithPhotoAndLongText }.All(v => v is >= 0 and <= 10_000)
            && r.LongTextMinLength is >= 10 and <= 2000
            && a.AbandonedCartPercent is >= 0 and <= 100 && a.AbandonedCartValidDays is >= 1 and <= 90
            && a.WinBackPercent is >= 0 and <= 100 && a.WinBackAfterDays is >= 15 and <= 365 && a.WinBackValidDays is >= 1 and <= 90
            && a.OccasionPercent is >= 0 and <= 100 && a.OccasionReminderDays is >= 1 and <= 60 && a.OccasionValidDays is >= 1 and <= 90;
        if (!ok)
        {
            return Error.Validation("VALIDATION_ERROR", "Parâmetros do programa fora dos limites.");
        }

        if (e.CashbackByCategory.Count > 50
            || e.CashbackByCategory.Any(c => string.IsNullOrWhiteSpace(c.CategoryId) || c.Percent is < 0 or > 100)
            || e.CashbackByCategory.Select(c => c.CategoryId.Trim()).Distinct(StringComparer.Ordinal).Count() != e.CashbackByCategory.Count)
        {
            return Error.Validation("VALIDATION_ERROR", "Cashback por categoria inválido: até 50 categorias, sem repetir, de 0 a 100%.");
        }

        return null;
    }

    private void ApplyReviewPoints(ReviewPointsTable r) =>
        (ReviewRatingOnlyPoints, ReviewWithTextPoints, ReviewWithLongTextPoints, ReviewWithPhotoPoints, ReviewWithPhotoAndLongTextPoints, ReviewLongTextMinLength) =
        (r.RatingOnly, r.WithText, r.WithLongText, r.WithPhoto, r.WithPhotoAndLongText, r.LongTextMinLength);

    private void ApplyAutomation(CouponAutomation a) =>
        (AbandonedCartPercent, AbandonedCartValidDays, WinBackPercent, WinBackAfterDays, WinBackValidDays, OccasionPercent, OccasionReminderDays, OccasionValidDays) =
        (a.AbandonedCartPercent, a.AbandonedCartValidDays, a.WinBackPercent, a.WinBackAfterDays, a.WinBackValidDays, a.OccasionPercent, a.OccasionReminderDays, a.OccasionValidDays);
}

/// <param name="Extras">Null = mantém pontos, opt-in, categorias e automações como estão.</param>
public sealed record LoyaltyProgramSpec(
    bool Enabled, decimal CashbackPercent, long CashbackMinRedemption, int CashbackExpiryDays, StackingMode Stacking,
    int MaxTotalDiscountPercent, int MaxCashbackPercentOfOrder, bool AllowCashbackWithCoupon, IReadOnlyList<LoyaltyTier> Tiers,
    LoyaltyProgramExtras? Extras = null);

public enum LoyaltyEntryKind
{
    Earn,
    Redeem,
    RedeemReversal,
    Expire,
    Adjust,

    /// <summary>Saída do programa: o saldo restante é zerado (o razão fica, é registro de um passivo que existiu).</summary>
    OptOut,

    /// <summary>Pontos de avaliação aprovada.</summary>
    ReviewReward,

    /// <summary>Pedido cancelado depois do acúmulo: retira o que sobrou do lote ganho.</summary>
    Revoke,
}

/// <summary>
/// Linha do razão de cashback (append-only, ADR 0003). Créditos são LOTES com saldo
/// restante e validade; débitos têm <see cref="Remaining"/> = 0.
/// </summary>
public sealed class LoyaltyEntry : Entity<Guid>, ITenantOwned
{
    private LoyaltyEntry()
        : base(Guid.Empty)
    {
        DedupeKey = string.Empty;
        Description = string.Empty;
    }

    internal LoyaltyEntry(
        TenantId tenantId, Guid accountId, LoyaltyEntryKind kind, long amount, long remaining, DateTimeOffset? expiresAt, string dedupeKey, string description, DateTimeOffset now,
        LoyaltyCurrency currency = LoyaltyCurrency.Cashback)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        AccountId = accountId;
        Kind = kind;
        Currency = currency;
        Amount = amount;
        Remaining = remaining;
        ExpiresAt = expiresAt;
        DedupeKey = dedupeKey;
        Description = description;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid AccountId { get; private set; }

    public LoyaltyEntryKind Kind { get; private set; }

    public LoyaltyCurrency Currency { get; private set; }

    /// <summary>Positivo = crédito; negativo = débito.</summary>
    public long Amount { get; private set; }

    public long Remaining { get; private set; }

    public DateTimeOffset? ExpiresAt { get; private set; }

    /// <summary>Derivada do fato de origem (<c>cashback:earn:{pedido}</c>): única por loja. Retry converge.</summary>
    public string DedupeKey { get; private set; }

    public string Description { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Aviso de "seu saldo vence em N dias" já enviado para este lote.</summary>
    public DateTimeOffset? ExpiryWarnedAt { get; private set; }

    internal void MarkExpiryWarned(DateTimeOffset now) => ExpiryWarnedAt ??= now;

    internal void Consume(long amount) => Remaining -= amount;
}

/// <summary>
/// Carteira de um comprador NA LOJA, identificado pelo e-mail normalizado (o login é opcional
/// no checkout; amarrar ao customerId faria o cliente perder saldo ao comprar sem logar).
/// RESGATAR, porém, exige sessão: devolver saldo por e-mail seria enumeração e gasto do saldo alheio.
/// </summary>
public sealed class LoyaltyAccount : AggregateRoot<Guid>, ITenantOwned
{
    private readonly List<LoyaltyEntry> _activeCredits = [];
    private readonly List<LoyaltyEntry> _newEntries = [];

    private LoyaltyAccount()
        : base(Guid.Empty)
    {
        Email = string.Empty;
        TierKey = string.Empty;
        FlowerKinds = [];
    }

    private LoyaltyAccount(TenantId tenantId, string email, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Email = email;
        TierKey = string.Empty;
        FlowerKinds = [];
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Email { get; private set; }

    /// <summary>Cache do saldo, gravado junto com o razão; recalculável pelos lotes.</summary>
    public long CashbackBalance { get; private set; }

    /// <summary>Cache do saldo de pontos (mesmo razão, outra moeda).</summary>
    public long PointsBalance { get; private set; }

    /// <summary>Nome do comprador (saudação dos e-mails do programa); vem do pedido.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>Última compra entregue: a régua de reativação mira quem cruzou N dias sem comprar.</summary>
    public DateTimeOffset? LastActivityAt { get; private set; }

    /// <summary>Último e-mail de reativação: um por período de inatividade (nova compra reabre).</summary>
    public DateTimeOffset? WinBackSentAt { get; private set; }

    /// <summary>
    /// Entra na régua de reativação: participa, já comprou, está parado desde antes de <paramref name="dormantSince"/>
    /// e ainda não recebeu o e-mail neste período de inatividade (uma compra nova reabre). Diferente do Nest (janela de
    /// um dia), o marcador não deixa ninguém de fora se o job ficar parado.
    /// </summary>
    public bool QueueWinBack(DateTimeOffset dormantSince, DateTimeOffset now)
    {
        if (OptInAt is null || OrdersCount == 0 || LastActivityAt is not { } last || last > dormantSince
            || (WinBackSentAt is { } sent && sent >= last))
        {
            return false;
        }

        WinBackSentAt = now;
        Raise(new LoyaltyWinBackDue(Id, TenantId, now));
        return true;
    }

    /// <summary>
    /// Aviso de cashback a vencer até <paramref name="until"/>: soma os lotes ainda não avisados; abaixo do mínimo de
    /// resgate não avisa (não há o que usar). Cada lote é avisado uma vez.
    /// </summary>
    public long QueueExpiryWarning(DateTimeOffset until, long minimum, DateTimeOffset now)
    {
        if (OptInAt is null)
        {
            return 0;
        }

        var lots = _activeCredits
            .Where(c => c.Currency == LoyaltyCurrency.Cashback && c.Remaining > 0 && c.ExpiresAt is { } at && at > now && at <= until && c.ExpiryWarnedAt is null)
            .ToList();
        var amount = lots.Sum(c => c.Remaining);
        if (amount <= 0 || amount < minimum)
        {
            return 0;
        }

        lots.ForEach(c => c.MarkExpiryWarned(now));
        Raise(new LoyaltyCashbackExpiring(Id, TenantId, amount, lots.Min(c => c.ExpiresAt!.Value), now));
        return amount;
    }

    /// <summary>Lembrete de data do CRM: só para quem aderiu (régua de marketing).</summary>
    public bool QueueOccasionReminder(Guid reminderId, DateTimeOffset now)
    {
        if (OptInAt is null)
        {
            return false;
        }

        Raise(new LoyaltyOccasionDue(Id, TenantId, reminderId, now));
        return true;
    }

    public long TotalSpentCents { get; private set; }

    public int OrdersCount { get; private set; }

    /// <summary>Categorias diferentes já compradas (requisito de alguns níveis).</summary>
    public List<string> FlowerKinds { get; private set; }

    public string TierKey { get; private set; }

    /// <summary>Aceite do titular (LGPD: o programa guarda histórico de ocasião). Null = não aderiu ou saiu.</summary>
    public DateTimeOffset? OptInAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Lotes de crédito com saldo (os esgotados ficam no banco, fora da memória).</summary>
    public IReadOnlyList<LoyaltyEntry> ActiveCredits => _activeCredits.AsReadOnly();

    /// <summary>Linhas criadas nesta operação (o repositório as insere).</summary>
    public IReadOnlyList<LoyaltyEntry> NewEntries => _newEntries.AsReadOnly();

    public static LoyaltyAccount Open(TenantId tenantId, string email, DateTimeOffset now) =>
        new(tenantId, email.Trim().ToLowerInvariant(), now);

    public void Earn(long amount, DateTimeOffset? expiresAt, string dedupeKey, string description, DateTimeOffset now, LoyaltyCurrency currency = LoyaltyCurrency.Cashback) =>
        Credit(LoyaltyEntryKind.Earn, amount, expiresAt, dedupeKey, description, now, currency);

    /// <summary>Pontos por avaliação aprovada (a chave é a avaliação: aprovar de novo não credita duas vezes).</summary>
    public void RewardReview(long points, DateTimeOffset? expiresAt, string dedupeKey, DateTimeOffset now) =>
        Credit(LoyaltyEntryKind.ReviewReward, points, expiresAt, dedupeKey, "Avaliação aprovada", now, LoyaltyCurrency.Points);

    /// <summary>
    /// Pedido cancelado depois de acumular: retira o que ainda sobra do lote ganho (o que já foi gasto não volta,
    /// como no Nest). Devolve quanto foi retirado.
    /// </summary>
    public long RevokeEarned(string earnDedupeKey, string description, DateTimeOffset now)
    {
        var lot = _activeCredits.FirstOrDefault(c => c.DedupeKey == earnDedupeKey && c.Remaining > 0);
        if (lot is null)
        {
            return 0;
        }

        var clawback = lot.Remaining;
        lot.Consume(clawback);
        _newEntries.Add(new LoyaltyEntry(TenantId, Id, LoyaltyEntryKind.Revoke, -clawback, 0, null, LoyaltyKeys.Revoke(lot.Id), description, now, lot.Currency));
        Recalculate();
        return clawback;
    }

    private void Credit(LoyaltyEntryKind kind, long amount, DateTimeOffset? expiresAt, string dedupeKey, string description, DateTimeOffset now, LoyaltyCurrency currency)
    {
        if (amount <= 0)
        {
            return;
        }

        var credit = new LoyaltyEntry(TenantId, Id, kind, amount, amount, expiresAt, dedupeKey, description, now, currency);
        _activeCredits.Add(credit);
        _newEntries.Add(credit);
        Recalculate();
    }

    /// <summary>Consome os lotes que vencem PRIMEIRO: o cliente nunca perde saldo que poderia ter usado.</summary>
    public Result Redeem(long amount, string dedupeKey, string description, DateTimeOffset now)
    {
        if (amount <= 0)
        {
            return Result.Success();
        }

        var usable = _activeCredits.Where(c => c.Currency == LoyaltyCurrency.Cashback && c.Remaining > 0 && (c.ExpiresAt is null || c.ExpiresAt > now))
            .OrderBy(c => c.ExpiresAt is null ? 1 : 0).ThenBy(c => c.ExpiresAt).ThenBy(c => c.CreatedAt).ToList();
        if (usable.Sum(c => c.Remaining) < amount)
        {
            return LoyaltyErrors.InsufficientBalance;
        }

        var left = amount;
        foreach (var credit in usable)
        {
            var take = Math.Min(left, credit.Remaining);
            credit.Consume(take);
            left -= take;
            if (left == 0)
            {
                break;
            }
        }

        _newEntries.Add(new LoyaltyEntry(TenantId, Id, LoyaltyEntryKind.Redeem, -amount, 0, null, dedupeKey, description, now));
        Recalculate();
        return Result.Success();
    }

    /// <summary>Pedido cancelado: o saldo usado volta como um lote novo.</summary>
    public void ReverseRedemption(long amount, DateTimeOffset? expiresAt, string dedupeKey, DateTimeOffset now)
    {
        var credit = new LoyaltyEntry(TenantId, Id, LoyaltyEntryKind.RedeemReversal, amount, amount, expiresAt, dedupeKey, "Saldo devolvido (pedido cancelado)", now);
        _activeCredits.Add(credit);
        _newEntries.Add(credit);
        Recalculate();
    }

    /// <summary>Zera os lotes vencidos, registrando a expiração no razão.</summary>
    public long ExpireCredits(DateTimeOffset now)
    {
        long expired = 0;
        foreach (var credit in _activeCredits.Where(c => c.Remaining > 0 && c.ExpiresAt <= now).ToList())
        {
            expired += credit.Remaining;
            _newEntries.Add(new LoyaltyEntry(TenantId, Id, LoyaltyEntryKind.Expire, -credit.Remaining, 0, null, $"{Prefix(credit.Currency)}:expire:{credit.Id}", "Saldo vencido", now, credit.Currency));
            credit.Consume(credit.Remaining);
        }

        Recalculate();
        return expired;
    }

    /// <summary>Ajuste manual da loja (cortesia ou correção), sempre com motivo.</summary>
    public Result Adjust(long amount, DateTimeOffset? expiresAt, string reason, string dedupeKey, DateTimeOffset now, LoyaltyCurrency currency = LoyaltyCurrency.Cashback)
    {
        if (amount > 0)
        {
            Credit(LoyaltyEntryKind.Adjust, amount, expiresAt, dedupeKey, reason, now, currency);
            return Result.Success();
        }

        return currency == LoyaltyCurrency.Cashback ? Redeem(-amount, dedupeKey, reason, now) : DebitPoints(-amount, dedupeKey, reason, now);
    }

    /// <summary>Débito de pontos (ajuste da loja): mesmo consumo pelo lote que vence primeiro.</summary>
    private Result DebitPoints(long amount, string dedupeKey, string description, DateTimeOffset now)
    {
        var usable = _activeCredits.Where(c => c.Currency == LoyaltyCurrency.Points && c.Remaining > 0 && (c.ExpiresAt is null || c.ExpiresAt > now))
            .OrderBy(c => c.ExpiresAt is null ? 1 : 0).ThenBy(c => c.ExpiresAt).ThenBy(c => c.CreatedAt).ToList();
        if (usable.Sum(c => c.Remaining) < amount)
        {
            return LoyaltyErrors.InsufficientPoints;
        }

        var left = amount;
        foreach (var credit in usable)
        {
            var take = Math.Min(left, credit.Remaining);
            credit.Consume(take);
            left -= take;
            if (left == 0)
            {
                break;
            }
        }

        _newEntries.Add(new LoyaltyEntry(TenantId, Id, LoyaltyEntryKind.Adjust, -amount, 0, null, dedupeKey, description, now, LoyaltyCurrency.Points));
        Recalculate();
        return Result.Success();
    }

    /// <summary>Adesão ao programa. Repetir não muda a data do primeiro aceite.</summary>
    public void OptIn(DateTimeOffset now) => OptInAt ??= now;

    /// <summary>
    /// Saída do programa: ZERA o saldo (manter saldo de quem pediu para sair é continuar tratando o titular como
    /// participante). Cada lote vira uma linha de baixa no razão, que é append-only.
    /// </summary>
    public void OptOut(DateTimeOffset now)
    {
        foreach (var credit in _activeCredits.Where(c => c.Remaining > 0).ToList())
        {
            _newEntries.Add(new LoyaltyEntry(TenantId, Id, LoyaltyEntryKind.OptOut, -credit.Remaining, 0, null, $"{Prefix(credit.Currency)}:optout:{credit.Id}", "Saída do programa de fidelidade", now, credit.Currency));
            credit.Consume(credit.Remaining);
        }

        OptInAt = null;
        FlowerKinds = [];
        Recalculate();
    }

    /// <summary>
    /// Eliminação LGPD do titular: troca o e-mail (a identidade da carteira) por um marcador único e ZERA saldo, histórico de compra, nível e
    /// aceite. As linhas do razão ficam (append-only, sem dado pessoal: só valores e chaves de pedido), com o restante baixado pelo repositório.
    /// </summary>
    public void Anonymize()
    {
        Email = $"anonimizado-{Id:N}@anonimizado.invalid";
        Name = string.Empty;
        CashbackBalance = 0;
        PointsBalance = 0;
        LastActivityAt = null;
        TotalSpentCents = 0;
        OrdersCount = 0;
        FlowerKinds = [];
        TierKey = string.Empty;
        OptInAt = null;
        foreach (var credit in _activeCredits)
        {
            credit.Consume(credit.Remaining);
        }
    }

    /// <summary>Compra entregue: atualiza histórico e nível. Devolve true quando o cliente SUBIU de nível (gatilho do e-mail).</summary>
    public bool RecordPurchase(long spentCents, IEnumerable<string> categories, IReadOnlyList<LoyaltyTier> tiers, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        OrdersCount++;
        TotalSpentCents += Math.Max(0, spentCents);
        FlowerKinds = [.. FlowerKinds.Union(categories, StringComparer.Ordinal)];
        LastActivityAt = now ?? LastActivityAt;
        var promoted = RefreshTier(tiers);
        if (promoted && now is { } at)
        {
            Raise(new LoyaltyTierReached(Id, TenantId, TierKey, at));
        }

        return promoted;
    }

    /// <summary>
    /// Pedido cancelado depois de acumular: desfaz a contribuição aos totais e reavalia o nível (quem subiu por ele desce).
    /// As categorias ficam: o conjunto não sabe se outra compra também as trouxe (como no Nest).
    /// </summary>
    public void UndoPurchase(long spentCents, IReadOnlyList<LoyaltyTier> tiers)
    {
        OrdersCount = Math.Max(0, OrdersCount - 1);
        TotalSpentCents = Math.Max(0, TotalSpentCents - Math.Max(0, spentCents));
        RefreshTier(tiers);
    }

    /// <summary>Guarda o nome para a saudação dos e-mails (o primeiro que vier; vazio não apaga).</summary>
    public void RememberName(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            Name = name.Trim()[..Math.Min(name.Trim().Length, 120)];
        }
    }

    /// <summary>Saldo que pode ser usado AGORA (lotes vencidos não contam, mesmo antes do job de expiração).</summary>
    public long AvailableCashback(DateTimeOffset now) => Available(LoyaltyCurrency.Cashback, now);

    public long AvailablePoints(DateTimeOffset now) => Available(LoyaltyCurrency.Points, now);

    public LoyaltyTier? TierIn(IReadOnlyList<LoyaltyTier> tiers) => tiers.FirstOrDefault(t => t.Key == TierKey);

    private long Available(LoyaltyCurrency currency, DateTimeOffset now) =>
        _activeCredits.Where(c => c.Currency == currency && c.Remaining > 0 && (c.ExpiresAt is null || c.ExpiresAt > now)).Sum(c => c.Remaining);

    private bool RefreshTier(IReadOnlyList<LoyaltyTier> tiers)
    {
        var next = LoyaltyTiers.Progress(tiers, OrdersCount, FlowerKinds.Count, TotalSpentCents).Current?.Key ?? string.Empty;
        if (next == TierKey)
        {
            return false;
        }

        var promoted = IndexOf(tiers, next) > IndexOf(tiers, TierKey);
        TierKey = next;
        return promoted;

        static int IndexOf(IReadOnlyList<LoyaltyTier> list, string key)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Key == key)
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private static string Prefix(LoyaltyCurrency currency) => currency == LoyaltyCurrency.Points ? "points" : "cashback";

    private void Recalculate()
    {
        CashbackBalance = _activeCredits.Where(c => c.Currency == LoyaltyCurrency.Cashback).Sum(c => c.Remaining);
        PointsBalance = _activeCredits.Where(c => c.Currency == LoyaltyCurrency.Points).Sum(c => c.Remaining);
    }
}

/// <summary>O cliente SUBIU de nível (uma vez por subida): gatilho do e-mail, pela outbox.</summary>
public sealed record LoyaltyTierReached(Guid AccountId, TenantId TenantId, string TierKey, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>Saldo de cashback perto de vencer: o aviso sai pela outbox.</summary>
public sealed record LoyaltyCashbackExpiring(Guid AccountId, TenantId TenantId, long AmountCents, DateTimeOffset ExpiresAt, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>Cliente que cruzou N dias sem comprar: o e-mail de reativação (com cupom) sai pela outbox.</summary>
public sealed record LoyaltyWinBackDue(Guid AccountId, TenantId TenantId, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>Data cadastrada no CRM chegando: o lembrete sai pela outbox.</summary>
public sealed record LoyaltyOccasionDue(Guid AccountId, TenantId TenantId, Guid ReminderId, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>Chaves de deduplicação derivadas do FATO de origem: retry converge para a mesma linha.</summary>
public static class LoyaltyKeys
{
    public static string Earn(Guid orderId) => $"cashback:earn:{orderId}";

    public static string Redeem(Guid orderId) => $"cashback:redeem:{orderId}";

    public static string Reverse(Guid orderId) => $"cashback:reverse:{orderId}";

    public static string PointsEarn(Guid orderId) => $"points:earn:{orderId}";

    public static string ReviewPoints(Guid reviewId) => $"points:review:{reviewId}";

    public static string Revoke(Guid entryId) => $"reverse:revoke:{entryId}";
}

public static class LoyaltyErrors
{
    public static readonly Error InsufficientBalance = Error.Conflict("CONFLICT", "Saldo de cashback insuficiente.");
    public static readonly Error InsufficientPoints = Error.Conflict("CONFLICT", "Saldo de pontos insuficiente.");
    public static readonly Error AccountNotFound = Error.NotFound("NOT_FOUND", "Conta de fidelidade não encontrada.");
}

public interface ILoyaltyRepository
{
    Task<LoyaltyProgram?> GetProgramAsync(CancellationToken cancellationToken);

    void Add(LoyaltyProgram program);

    void Add(LoyaltyAccount account);

    /// <summary>Conta pelo e-mail, travando a linha (resgate e acúmulo concorrentes não se atropelam).</summary>
    Task<LoyaltyAccount?> GetForUpdateAsync(string email, CancellationToken cancellationToken);

    Task<LoyaltyAccount?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken);

    Task<LoyaltyAccount?> FindAsync(string email, CancellationToken cancellationToken);

    Task<bool> EntryExistsAsync(string dedupeKey, CancellationToken cancellationToken);

    /// <summary>Insere as linhas novas do razão (append-only: nunca atualiza nem apaga as antigas, só o saldo dos lotes).</summary>
    void Track(LoyaltyAccount account);
}
