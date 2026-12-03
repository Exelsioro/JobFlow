using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobFlow.Infrastructure.Migrations;

[DbContext(typeof(JobFlowDb))]
[Migration("20261126000000_RemoveScheduledTasks")]
public sealed class RemoveScheduledTasks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<DateTime>("RemovedAt", "Tasks", type: "TEXT", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("RemovedAt", "Tasks");
}
