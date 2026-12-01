using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Netora.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NormalizeLegacyRouterSyncStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Missing describes live router state. It does not record a provisioning attempt.
            migrationBuilder.Sql("""
                UPDATE [Customers]
                SET [RouterSyncStatus] = N'NotSent'
                WHERE [RouterSyncStatus] = N'Missing';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restoring the invalid value would make these records unreadable to older app versions.
        }
    }
}
