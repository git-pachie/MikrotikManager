using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Netora.Domain.Customers;

namespace Netora.Infrastructure.Persistence.Configurations;

internal sealed class PppoeUsagePollConfiguration : IEntityTypeConfiguration<PppoeUsagePoll>
{
    public void Configure(EntityTypeBuilder<PppoeUsagePoll> builder)
    {
        builder.ToTable("PppoeUsagePolls");
        builder.Property(p => p.RouterKey).HasMaxLength(300);
        builder.HasIndex(p => new { p.RouterKey, p.SampledAtUtc }).IsUnique();
        builder.HasMany(p => p.Samples).WithOne().HasForeignKey(s => s.PollId);
    }
}

internal sealed class PppoeUsageSampleConfiguration : IEntityTypeConfiguration<PppoeUsageSample>
{
    public void Configure(EntityTypeBuilder<PppoeUsageSample> builder)
    {
        builder.ToTable("PppoeUsageSamples");
        builder.Property(s => s.Username).HasMaxLength(256);
        builder.Property(s => s.ConnectionKey).HasMaxLength(64).IsUnicode(false);
        builder.Property(s => s.UploadBytes).HasPrecision(20, 0);
        builder.Property(s => s.DownloadBytes).HasPrecision(20, 0);
        builder.Property(s => s.UploadDeltaBytes).HasPrecision(20, 0);
        builder.Property(s => s.DownloadDeltaBytes).HasPrecision(20, 0);
        builder.HasOne<Customer>().WithMany().HasForeignKey(s => s.CustomerId).OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(s => new { s.PollId, s.ConnectionKey }).IsUnique();
    }
}
