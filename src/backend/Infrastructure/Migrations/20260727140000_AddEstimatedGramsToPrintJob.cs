using Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

[DbContext(typeof(FilamentDbContext))]
[Migration("20260727140000_AddEstimatedGramsToPrintJob")]
public class AddEstimatedGramsToPrintJob : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<float>(
            name: "EstimatedGrams",
            table: "PrintJobs",
            type: "REAL",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "EstimatedGrams",
            table: "PrintJobs");
    }
}
