using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YuYou.Gateway.Migrations
{
    /// <inheritdoc />
    public partial class AddTargetColumn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Target",
                table: "Targets",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Target",
                table: "Targets");
        }
    }
}
