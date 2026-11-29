using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Netora.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PppoeUsageAccounting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PppoeUsagePolls",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RouterKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    SampledAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    SkippedInterfaces = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PppoeUsagePolls", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PppoeUsageSamples",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PollId = table.Column<long>(type: "bigint", nullable: false),
                    CustomerId = table.Column<int>(type: "int", nullable: true),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    ConnectionKey = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    UploadBytes = table.Column<decimal>(type: "decimal(20,0)", precision: 20, scale: 0, nullable: false),
                    DownloadBytes = table.Column<decimal>(type: "decimal(20,0)", precision: 20, scale: 0, nullable: false),
                    UploadDeltaBytes = table.Column<decimal>(type: "decimal(20,0)", precision: 20, scale: 0, nullable: true),
                    DownloadDeltaBytes = table.Column<decimal>(type: "decimal(20,0)", precision: 20, scale: 0, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PppoeUsageSamples", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PppoeUsageSamples_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_PppoeUsageSamples_PppoeUsagePolls_PollId",
                        column: x => x.PollId,
                        principalTable: "PppoeUsagePolls",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PppoeUsagePolls_RouterKey_SampledAtUtc",
                table: "PppoeUsagePolls",
                columns: new[] { "RouterKey", "SampledAtUtc" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PppoeUsageSamples_CustomerId",
                table: "PppoeUsageSamples",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_PppoeUsageSamples_PollId_ConnectionKey",
                table: "PppoeUsageSamples",
                columns: new[] { "PollId", "ConnectionKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PppoeUsageSamples");

            migrationBuilder.DropTable(
                name: "PppoeUsagePolls");
        }
    }
}
