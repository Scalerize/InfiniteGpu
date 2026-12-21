using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddResourceAdmissionAndDeviceCapabilities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "RequiredComputeTops",
                table: "Tasks",
                type: "float",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<long>(
                name: "RequiredDiskBytes",
                table: "Tasks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<double>(
                name: "RequiredNetworkMbps",
                table: "Tasks",
                type: "float",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<long>(
                name: "RequiredRamBytes",
                table: "Tasks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "RequiredVideoMemoryBytes",
                table: "Tasks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresGpu",
                table: "Tasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresNpu",
                table: "Tasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "ResourceSafetyFactor",
                table: "Tasks",
                type: "decimal(4,3)",
                nullable: false,
                defaultValue: 0.80m);

            migrationBuilder.AddColumn<double>(
                name: "RequiredComputeTops",
                table: "Subtasks",
                type: "float",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<long>(
                name: "RequiredDiskBytes",
                table: "Subtasks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<double>(
                name: "RequiredNetworkMbps",
                table: "Subtasks",
                type: "float",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<long>(
                name: "RequiredRamBytes",
                table: "Subtasks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "RequiredVideoMemoryBytes",
                table: "Subtasks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresGpu",
                table: "Subtasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresNpu",
                table: "Subtasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "ResourceSafetyFactor",
                table: "Subtasks",
                type: "decimal(4,3)",
                nullable: false,
                defaultValue: 0.80m);

            migrationBuilder.AddColumn<long>(
                name: "AvailableDiskBytes",
                table: "Devices",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "AvailableRamBytes",
                table: "Devices",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "AvailableVideoMemoryBytes",
                table: "Devices",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "CapabilitiesMeasuredAtUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "ComputeTops",
                table: "Devices",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExecutionProvider",
                table: "Devices",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HardwareCapabilitiesJson",
                table: "Devices",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasGpu",
                table: "Devices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasNpu",
                table: "Devices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "MaxConcurrentTasks",
                table: "Devices",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<double>(
                name: "NetworkLatencyMs",
                table: "Devices",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "NetworkMbps",
                table: "Devices",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TotalRamBytes",
                table: "Devices",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "TotalVideoMemoryBytes",
                table: "Devices",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RequiredComputeTops",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RequiredDiskBytes",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RequiredNetworkMbps",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RequiredRamBytes",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RequiredVideoMemoryBytes",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RequiresGpu",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RequiresNpu",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "ResourceSafetyFactor",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RequiredComputeTops",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "RequiredDiskBytes",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "RequiredNetworkMbps",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "RequiredRamBytes",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "RequiredVideoMemoryBytes",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "RequiresGpu",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "RequiresNpu",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "ResourceSafetyFactor",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "AvailableDiskBytes",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "AvailableRamBytes",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "AvailableVideoMemoryBytes",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "CapabilitiesMeasuredAtUtc",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "ComputeTops",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "ExecutionProvider",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "HardwareCapabilitiesJson",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "HasGpu",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "HasNpu",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "MaxConcurrentTasks",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "NetworkLatencyMs",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "NetworkMbps",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "TotalRamBytes",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "TotalVideoMemoryBytes",
                table: "Devices");
        }
    }
}
