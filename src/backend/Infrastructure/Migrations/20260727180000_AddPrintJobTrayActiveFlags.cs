using Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

[DbContext(typeof(FilamentDbContext))]
[Migration("20260727180000_AddPrintJobTrayActiveFlags")]
public class AddPrintJobTrayActiveFlags : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "Tray1Active",
            table: "PrintJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<float>(
            name: "Tray1Weight",
            table: "PrintJobs",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Tray2Active",
            table: "PrintJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<float>(
            name: "Tray2Weight",
            table: "PrintJobs",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Tray3Active",
            table: "PrintJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<float>(
            name: "Tray3Weight",
            table: "PrintJobs",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Tray4Active",
            table: "PrintJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<float>(
            name: "Tray4Weight",
            table: "PrintJobs",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "ExtraActive",
            table: "PrintJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<float>(
            name: "ExtraWeight",
            table: "PrintJobs",
            type: "REAL",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "Tray1Active", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "Tray1Weight", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "Tray2Active", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "Tray2Weight", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "Tray3Active", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "Tray3Weight", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "Tray4Active", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "Tray4Weight", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "ExtraActive", table: "PrintJobs");
        migrationBuilder.DropColumn(name: "ExtraWeight", table: "PrintJobs");
    }
}
