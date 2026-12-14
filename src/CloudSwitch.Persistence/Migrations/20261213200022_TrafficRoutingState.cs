using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CloudSwitch.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrafficRoutingState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TrafficRouteStates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeploymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ZoneReference = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RecordName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RecordType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TargetEndpoint = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    TtlSeconds = table.Column<int>(type: "integer", nullable: false),
                    TlsMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PriorState = table.Column<string>(type: "text", nullable: true),
                    DesiredState = table.Column<string>(type: "text", nullable: false),
                    ObservedState = table.Column<string>(type: "text", nullable: true),
                    FencingToken = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrafficRouteStates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TrafficRouteStates_JobId",
                table: "TrafficRouteStates",
                column: "JobId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TrafficRouteStates");
        }
    }
}
