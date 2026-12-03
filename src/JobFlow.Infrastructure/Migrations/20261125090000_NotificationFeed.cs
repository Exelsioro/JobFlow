using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobFlow.Infrastructure.Migrations;

[DbContext(typeof(JobFlowDb))]
[Migration("20261125090000_NotificationFeed")]
public sealed class NotificationFeed : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE NotificationFeed (Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
          NotificationId TEXT NOT NULL UNIQUE REFERENCES Notification(Id) ON DELETE CASCADE);
        INSERT INTO NotificationFeed(NotificationId) SELECT Id FROM Notification ORDER BY CreatedAt, Id;
        CREATE TRIGGER AppendNotification AFTER INSERT ON Notification BEGIN
          INSERT INTO NotificationFeed(NotificationId) VALUES (NEW.Id);
        END;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TRIGGER AppendNotification; DROP TABLE NotificationFeed;");
}
