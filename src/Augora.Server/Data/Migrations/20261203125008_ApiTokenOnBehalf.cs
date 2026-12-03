using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Augora.Server.Data.Migrations;

/// <inheritdoc />
public partial class ApiTokenOnBehalf : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "CanActOnBehalf",
            table: "ApiTokens",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CanActOnBehalf",
            table: "ApiTokens");
    }
}
