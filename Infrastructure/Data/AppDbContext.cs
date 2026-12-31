using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;

using dotnetApp.Domain.Entities;

namespace dotnetApp.Infrastructure.Data;

public class AppDbContext : IdentityDbContext<ApplicationUser>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }
    public DbSet<Alert> Alerts { get; set; } = null!;
    public DbSet<Stock> Stocks { get; set; } = null!;
    public DbSet<MarketStatus> MarketStatus { get; set; } = null!;
    public DbSet<MarketIndices> MarketIndices { get; set; } = null!;
    public DbSet<Profile> Profiles { get; set; } = null!;
    public DbSet<WatchlistItem> WatchlistItems { get; set; } = null!;
    public DbSet<Portfolio> Portfolios { get; set; } = null!;
    public DbSet<PortfolioHolding> PortfolioHoldings { get; set; } = null!;
    public DbSet<PortfolioTransaction> PortfolioTransactions { get; set; } = null!;
    public DbSet<PortfolioSnapshot> PortfolioSnapshots { get; set; } = null!;
    public DbSet<CurrencyExchangeRate> CurrencyExchangeRates { get; set; } = null!;
    public DbSet<OtpRecord> OtpRecords { get; set; } = null!;
    public DbSet<NewsArticle> NewsArticles { get; set; } = null!;
    public DbSet<Dividend> Dividends { get; set; } = null!;
    public DbSet<DeviceToken> DeviceTokens { get; set; } = null!;
    public DbSet<CsePriceDaily> CsePriceDaily { get; set; } = null!;
    public DbSet<CseIndexDaily> CseIndexDaily { get; set; } = null!;
    public DbSet<CseMarketDaily> CseMarketDaily { get; set; } = null!;
    public DbSet<CseSecurity> CseSecurities { get; set; } = null!;
    public DbSet<CseFinancialReport> CseFinancialReports { get; set; } = null!;
    public DbSet<HoldingAlertSettings> HoldingAlertSettings { get; set; } = null!;
    public DbSet<HoldingAlertEvent> HoldingAlertEvents { get; set; } = null!;
    public DbSet<DailyBriefingSettings> DailyBriefingSettings { get; set; } = null!;
    public DbSet<StockScreen> StockScreens { get; set; } = null!;
    public DbSet<UserGuideState> UserGuideStates { get; set; } = null!;
    public DbSet<StockRecommendation> StockRecommendations { get; set; } = null!;
    public DbSet<RecommendationRun> RecommendationRuns { get; set; } = null!;
    public DbSet<CryptoRecommendation> CryptoRecommendations { get; set; } = null!;
    public DbSet<CryptoRecommendationRun> CryptoRecommendationRuns { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<OtpRecord>(entity =>
        {
            entity.ToTable("OtpRecords");
            entity.HasKey(o => o.Id);
            entity.Property(o => o.Email).IsRequired().HasMaxLength(255);
            entity.Property(o => o.Code).IsRequired().HasMaxLength(10);
            entity.Property(o => o.Purpose).IsRequired().HasMaxLength(50);
            entity.HasIndex(o => new { o.Email, o.Purpose, o.IsUsed });
        });

        // builder.Entity<IdentityUser>(entity =>
        // {
        //     entity.Property(u => u.NormalizedUserName).HasMaxLength(191);
        //     entity.Property(u => u.NormalizedEmail).HasMaxLength(191);
        // });

        builder.Entity<IdentityRole>(entity =>
        {
            entity.Property(r => r.Name).HasMaxLength(191);
            entity.Property(r => r.NormalizedName).HasMaxLength(191);
        });

        builder.Entity<ApplicationUser>(entity =>
        {
            entity.Property(u => u.NormalizedUserName).HasMaxLength(191);
            entity.Property(u => u.NormalizedEmail).HasMaxLength(191);
        });

        builder.Entity<Stock>()
            .HasIndex(s => s.Symbol)
            .IsUnique();

        builder.Entity<MarketStatus>(entity =>
        {
            entity.ToTable("CseMarketStatus");

            entity.HasKey(e => e.Id);

            entity.Property(e => e.Id)
                .ValueGeneratedNever();
        });

        builder.Entity<MarketIndices>(entity =>
        {
            entity.ToTable("CseMarketIndices");
        });

        builder.Entity<MarketIndices>()
            .Property(e => e.IndexType)
            .HasConversion<string>();

        builder.Entity<ApplicationUser>()
            .HasOne(u => u.Profile)
            .WithOne(p => p.User)
            .HasForeignKey<Profile>(p => p.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Profile>(entity =>
        {
            entity.ToTable("Profiles");
            entity.HasIndex(p => p.UserId);
        });

        builder.Entity<WatchlistItem>(entity =>
        {
            entity.ToTable("WatchlistItems");

            entity.HasKey(w => w.Id);

            entity.Property(w => w.UserId)
                .IsRequired()
                .HasMaxLength(255);

            entity.Property(w => w.Symbol)
                .IsRequired()
                .HasMaxLength(20);

            entity.Property(w => w.Market)
                .IsRequired()
                .HasMaxLength(10)
                .HasDefaultValue(WatchlistMarkets.Cse);

            entity.Property(w => w.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            entity.HasIndex(w => new { w.UserId, w.Symbol })
                .IsUnique();

            entity.HasOne(w => w.User)
                .WithMany(u => u.WatchlistItems)
                .HasForeignKey(w => w.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Portfolio ──────────────────────────────────────────────────────────
        builder.Entity<Portfolio>(entity =>
        {
            entity.ToTable("Portfolios");
            entity.HasKey(p => p.Id);

            entity.Property(p => p.Name).IsRequired().HasMaxLength(100);
            entity.Property(p => p.BaseCurrency).IsRequired().HasMaxLength(10);
            entity.Property(p => p.Type).HasConversion<string>();
            entity.Property(p => p.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            entity.HasOne(p => p.User)
                .WithMany(u => u.Portfolios)
                .HasForeignKey(p => p.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── PortfolioTransaction ───────────────────────────────────────────────
        builder.Entity<PortfolioTransaction>(entity =>
        {
            entity.ToTable("PortfolioTransactions");
            entity.Property(t => t.Type).HasConversion<string>().HasMaxLength(30);
            entity.HasIndex(t => new { t.PortfolioId, t.ExecutedAt });

            entity.HasOne(t => t.Portfolio)
                .WithMany(p => p.Transactions)
                .HasForeignKey(t => t.PortfolioId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── PortfolioHolding ───────────────────────────────────────────────────
        builder.Entity<PortfolioHolding>(entity =>
        {
            entity.ToTable("PortfolioHoldings");
            entity.HasKey(h => h.Id);

            entity.Property(h => h.Symbol).IsRequired().HasMaxLength(30);
            entity.Property(h => h.AssetType).HasConversion<string>();
            entity.Property(h => h.Quantity).HasColumnType("decimal(28,8)");
            entity.Property(h => h.AverageBuyPrice).HasColumnType("decimal(28,8)");
            entity.Property(h => h.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");
            entity.Property(h => h.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            // A portfolio cannot have duplicate symbols
            entity.HasIndex(h => new { h.PortfolioId, h.Symbol }).IsUnique();

            entity.HasOne(h => h.Portfolio)
                .WithMany(p => p.Holdings)
                .HasForeignKey(h => h.PortfolioId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── PortfolioSnapshot ──────────────────────────────────────────────────
        builder.Entity<PortfolioSnapshot>(entity =>
        {
            entity.ToTable("PortfolioSnapshots");
            entity.HasKey(s => s.Id);

            entity.Property(s => s.UserId).IsRequired().HasMaxLength(255);
            entity.Property(s => s.CapturedAt).HasColumnType("datetime(6)");
            entity.Property(s => s.TotalValueLkr).HasColumnType("decimal(28,8)");
            entity.Property(s => s.TotalValueUsdt).HasColumnType("decimal(28,8)");
            entity.Property(s => s.TotalProfitLossLkr).HasColumnType("decimal(28,8)");
            entity.Property(s => s.TotalProfitLossUsdt).HasColumnType("decimal(28,8)");
            entity.Property(s => s.UsdtToLkrRate).HasColumnType("decimal(18,6)");
            entity.Property(s => s.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            // The graph reads a time window for one user (and optionally one portfolio).
            entity.HasIndex(s => new { s.UserId, s.CapturedAt });
            entity.HasIndex(s => new { s.PortfolioId, s.CapturedAt });

            entity.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            // Deleting a portfolio drops its own history but leaves the
            // aggregate net-worth series (PortfolioId == null) intact.
            entity.HasOne(s => s.Portfolio)
                .WithMany()
                .HasForeignKey(s => s.PortfolioId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── CurrencyExchangeRate ───────────────────────────────────────────────
        builder.Entity<CurrencyExchangeRate>(entity =>
        {
            entity.ToTable("CurrencyExchangeRates");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Rate).HasColumnType("decimal(18,6)");
            entity.Property(r => r.LastUpdated).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            // e.g. only one USDT -> LKR row at any time
            entity.HasIndex(r => new { r.FromCurrency, r.ToCurrency }).IsUnique();
        });

        // ── NewsArticle ────────────────────────────────────────────────────────
        builder.Entity<NewsArticle>(entity =>
        {
            entity.ToTable("NewsArticles");
            entity.HasKey(n => n.Id);
            entity.Property(n => n.ExternalId).IsRequired().HasMaxLength(255);
            entity.Property(n => n.Title).IsRequired().HasMaxLength(500);
            entity.Property(n => n.Source).HasMaxLength(150);
            entity.Property(n => n.MarketCategory).HasMaxLength(50);
            entity.Property(n => n.Sentiment).HasMaxLength(30);

            entity.HasIndex(n => n.ExternalId).IsUnique();
            entity.HasIndex(n => n.MarketCategory);
            entity.HasIndex(n => n.PublishedAt);
            entity.HasIndex(n => n.IsModelValidated);
            entity.HasIndex(n => n.IsRelevant);
        });

        // ── Dividend ────────────────────────────────────────────────────────
        builder.Entity<Dividend>(entity =>
        {
            entity.ToTable("Dividends");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Symbol).IsRequired().HasMaxLength(20);
            entity.Property(d => d.BaseSymbol).IsRequired().HasMaxLength(20);
            entity.Property(d => d.CompanyName).IsRequired().HasMaxLength(200);
            entity.Property(d => d.DateOfAnnouncement).HasColumnType("datetime");
            entity.Property(d => d.VotingDivPerShare).HasColumnType("decimal(28,8)");
            entity.Property(d => d.NonVotingDivPerShare).HasColumnType("decimal(28,8)");
            entity.Property(d => d.FinancialYear).HasMaxLength(50);
            entity.Property(d => d.RecordDate).HasColumnType("datetime");
            entity.Property(d => d.PaymentDate).HasColumnType("datetime");
            entity.Property(d => d.AgmDate).HasColumnType("datetime");
            entity.Property(d => d.PaymentDateRaw).HasMaxLength(100);
            entity.Property(d => d.AgmDateRaw).HasMaxLength(100);

            // Upsert key for the CSE ingestion job.
            entity.HasIndex(d => d.CseAnnouncementId).IsUnique();

            // Serves the "upcoming dividends" query (filter + order on RecordDate).
            entity.HasIndex(d => d.RecordDate);

            // Serves per-symbol history: equality on BaseSymbol, ordered by RecordDate.
            entity.HasIndex(d => new { d.BaseSymbol, d.RecordDate });
        });

        // ── DeviceToken ─────────────────────────────────────────────────────
        builder.Entity<DeviceToken>(entity =>
        {
            entity.ToTable("DeviceTokens");
            entity.HasKey(d => d.Id);

            entity.Property(d => d.UserId).IsRequired().HasMaxLength(255);
            // Expo tokens are ~41 chars; 255 leaves room for a format change.
            entity.Property(d => d.Token).IsRequired().HasMaxLength(255);
            entity.Property(d => d.Platform).HasMaxLength(20);
            entity.Property(d => d.DeviceName).HasMaxLength(100);
            entity.Property(d => d.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");
            entity.Property(d => d.LastSeenAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            // One row per device, so re-registering under a second account moves
            // the token instead of double-sending to the same handset.
            entity.HasIndex(d => d.Token).IsUnique();

            // Serves the alert job's "active tokens for this user" lookup.
            entity.HasIndex(d => new { d.UserId, d.IsActive });

            entity.HasOne(d => d.User)
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── CSE price history (CseHistoryJob) ───────────────────────────────
        builder.Entity<CsePriceDaily>(entity =>
        {
            entity.ToTable("CsePriceDaily");
            entity.HasIndex(p => new { p.Symbol, p.TradeDate }).IsUnique();
            entity.HasIndex(p => p.TradeDate);
        });

        builder.Entity<CseIndexDaily>(entity =>
        {
            entity.ToTable("CseIndexDaily");
            entity.HasIndex(i => new { i.IndexCode, i.TradeDate }).IsUnique();
        });

        builder.Entity<CseMarketDaily>(entity =>
        {
            entity.ToTable("CseMarketDaily");
            entity.HasIndex(m => m.TradeDate).IsUnique();
        });

        builder.Entity<CseSecurity>(entity =>
        {
            entity.ToTable("CseSecurities");
            entity.HasIndex(s => s.Symbol).IsUnique();
        });

        builder.Entity<CseFinancialReport>(entity =>
        {
            entity.ToTable("CseFinancialReports");
            entity.HasIndex(r => r.CseReportId).IsUnique();
            entity.HasIndex(r => new { r.Symbol, r.PeriodEnd });
        });

        // ── Smarter alerts on holdings (HoldingAlertJob) ─────────────────────
        builder.Entity<HoldingAlertSettings>(entity =>
        {
            entity.ToTable("HoldingAlertSettings");
            entity.HasIndex(s => s.UserId).IsUnique();
            entity.Property(s => s.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            entity.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<HoldingAlertEvent>(entity =>
        {
            entity.ToTable("HoldingAlertEvents");
            entity.Property(e => e.Kind).HasConversion<string>().HasMaxLength(30);

            // The de-duplication guard: one notification per event.
            entity.HasIndex(e => new { e.UserId, e.Symbol, e.Kind, e.DedupeKey }).IsUnique();

            // Serves the dashboard's "recent holding alerts" feed.
            entity.HasIndex(e => new { e.UserId, e.SentAt });

            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Morning portfolio briefing (DailyBriefingJob) ───────────────────
        builder.Entity<DailyBriefingSettings>(entity =>
        {
            entity.ToTable("DailyBriefingSettings");
            entity.HasIndex(s => s.UserId).IsUnique();
            entity.Property(s => s.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            entity.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Saved stock screens (StockScreenJob) ────────────────────────────
        builder.Entity<StockScreen>(entity =>
        {
            entity.ToTable("StockScreens");
            entity.HasIndex(s => s.UserId);
            entity.Property(s => s.CriteriaJson).HasColumnType("text");
            entity.Property(s => s.LastMatchesJson).HasColumnType("text");
            entity.Property(s => s.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");
            entity.Property(s => s.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            entity.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── CSE recommendations (RecommendationJob) ─────────────────────────
        builder.Entity<StockRecommendation>(entity =>
        {
            entity.ToTable("StockRecommendations");
            entity.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
            entity.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            entity.Property(r => r.Verdict).HasConversion<string>().HasMaxLength(10);
            entity.HasIndex(r => new { r.Status, r.Kind });
            entity.HasIndex(r => new { r.SessionDate, r.Kind });
            entity.HasIndex(r => new { r.UserId, r.SessionDate });
            entity.HasIndex(r => r.Symbol);
        });

        builder.Entity<RecommendationRun>(entity =>
        {
            entity.ToTable("RecommendationRuns");
            entity.HasIndex(r => r.SessionDate).IsUnique();
        });

        // ── Crypto recommendations (CryptoRecommendationJob) ────────────────
        builder.Entity<CryptoRecommendation>(entity =>
        {
            entity.ToTable("CryptoRecommendations");
            entity.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            entity.HasIndex(r => r.Status);
            entity.HasIndex(r => new { r.CandleDate, r.Symbol });
            entity.HasIndex(r => r.Symbol);
        });

        builder.Entity<CryptoRecommendationRun>(entity =>
        {
            entity.ToTable("CryptoRecommendationRuns");
            entity.HasIndex(r => r.CandleDate).IsUnique();
        });

        // ── Welcome guide (feature tour) progress ───────────────────────────
        builder.Entity<UserGuideState>(entity =>
        {
            entity.ToTable("UserGuideStates");
            entity.HasIndex(g => g.UserId).IsUnique();
            entity.Property(g => g.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP(6)");

            entity.HasOne(g => g.User)
                .WithMany()
                .HasForeignKey(g => g.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
