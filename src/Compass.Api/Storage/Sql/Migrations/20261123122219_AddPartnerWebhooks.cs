using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Compass.Api.Storage.Sql.Migrations
{
    /// <inheritdoc />
    public partial class AddPartnerWebhooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "CustomerId",
                table: "WebhookDeliveries",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true,
                collation: "Latin1_General_100_BIN2",
                oldClrType: typeof(string),
                oldType: "varchar(64)",
                oldUnicode: false,
                oldMaxLength: 64,
                oldCollation: "Latin1_General_100_BIN2");

            migrationBuilder.AddColumn<string>(
                name: "PartnerId",
                table: "WebhookDeliveries",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true,
                collation: "Latin1_General_100_BIN2");

            migrationBuilder.AddColumn<string>(
                name: "WebhookSecret",
                table: "Partners",
                type: "varchar(128)",
                unicode: false,
                maxLength: 128,
                nullable: false,
                defaultValue: "");

            // Partners created before this migration get their own random signing secret (never an empty one).
            migrationBuilder.Sql(
                "UPDATE Partners SET WebhookSecret = 'whsec_' + LOWER(CONVERT(varchar(64), CRYPT_GEN_RANDOM(20), 2)) WHERE WebhookSecret = '';");

            migrationBuilder.AddColumn<string>(
                name: "WebhookUrl",
                table: "Partners",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_WebhookDeliveries_PartnerId_CreatedAt",
                table: "WebhookDeliveries",
                columns: new[] { "PartnerId", "CreatedAt" });

            migrationBuilder.AddForeignKey(
                name: "FK_WebhookDeliveries_Partners_PartnerId",
                table: "WebhookDeliveries",
                column: "PartnerId",
                principalTable: "Partners",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_WebhookDeliveries_Partners_PartnerId",
                table: "WebhookDeliveries");

            migrationBuilder.DropIndex(
                name: "IX_WebhookDeliveries_PartnerId_CreatedAt",
                table: "WebhookDeliveries");

            migrationBuilder.DropColumn(
                name: "PartnerId",
                table: "WebhookDeliveries");

            migrationBuilder.DropColumn(
                name: "WebhookSecret",
                table: "Partners");

            migrationBuilder.DropColumn(
                name: "WebhookUrl",
                table: "Partners");

            migrationBuilder.AlterColumn<string>(
                name: "CustomerId",
                table: "WebhookDeliveries",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: false,
                defaultValue: "",
                collation: "Latin1_General_100_BIN2",
                oldClrType: typeof(string),
                oldType: "varchar(64)",
                oldUnicode: false,
                oldMaxLength: 64,
                oldNullable: true,
                oldCollation: "Latin1_General_100_BIN2");
        }
    }
}
