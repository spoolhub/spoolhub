using Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

[DbContext(typeof(FilamentDbContext))]
[Migration("20260727160000_AddPrintJobAmsMappingAndGcodeFileName")]
public class AddPrintJobAmsMappingAndGcodeFileName : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AmsMapping",
            table: "PrintJobs",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "GcodeFileName",
            table: "PrintJobs",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AmsMapping",
            table: "PrintJobs");

        migrationBuilder.DropColumn(
            name: "GcodeFileName",
            table: "PrintJobs");
    }
}
