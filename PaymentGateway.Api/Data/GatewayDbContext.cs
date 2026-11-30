using Microsoft.EntityFrameworkCore;
using PaymentGateway.Api.Models;

namespace PaymentGateway.Api.Data;

public class GatewayDbContext : DbContext
{
    public GatewayDbContext(DbContextOptions<GatewayDbContext> options) : base(options)
    {
    }

    public DbSet<WebhookEventRecord> WebhookEvents => Set<WebhookEventRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<WebhookEventRecord>(entity =>
        {
            entity.ToTable("WebhookEvents");
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => e.EventId).IsUnique();
            entity.Property(e => e.EventId).IsRequired().HasMaxLength(128);
            entity.Property(e => e.EventType).IsRequired().HasMaxLength(128);
            entity.Property(e => e.TransactionId).IsRequired().HasMaxLength(128);
            entity.Property(e => e.OrderId).IsRequired().HasMaxLength(128);
            entity.Property(e => e.RawPayload).IsRequired();
            entity.Property(e => e.Status)
                .IsRequired()
                .HasConversion<string>()
                .HasMaxLength(32);
            entity.Property(e => e.LastError).HasMaxLength(2048);
        });
    }
}
