using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GUtv_backend_dotnet.Migrations
{
    /// <inheritdoc />
    public partial class AddTrigramSearchIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    CREATE EXTENSION IF NOT EXISTS pg_trgm;
                    CREATE INDEX IF NOT EXISTS "IX_Bookings_Reason_Trgm" ON "Bookings" USING gin ("Reason" gin_trgm_ops);
                    CREATE INDEX IF NOT EXISTS "IX_Users_Name_Trgm" ON "Users" USING gin ("Name" gin_trgm_ops);
                    CREATE INDEX IF NOT EXISTS "IX_Users_Login_Trgm" ON "Users" USING gin ("Login" gin_trgm_ops);
                    CREATE INDEX IF NOT EXISTS "IX_Users_TelegramUsername_Trgm" ON "Users" USING gin ("TelegramUsername" gin_trgm_ops) WHERE "TelegramUsername" IS NOT NULL;
                    CREATE INDEX IF NOT EXISTS "IX_EqModels_Name_Trgm" ON "EqModels" USING gin ("Name" gin_trgm_ops);
                    CREATE INDEX IF NOT EXISTS "IX_Feedbacks_Subject_Trgm" ON "Feedbacks" USING gin ("Subject" gin_trgm_ops);
                EXCEPTION
                    WHEN insufficient_privilege OR undefined_file OR feature_not_supported OR undefined_object THEN
                        RAISE NOTICE 'Skipping pg_trgm indexes: %', SQLERRM;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS "IX_Bookings_Reason_Trgm";
                DROP INDEX IF EXISTS "IX_Users_Name_Trgm";
                DROP INDEX IF EXISTS "IX_Users_Login_Trgm";
                DROP INDEX IF EXISTS "IX_Users_TelegramUsername_Trgm";
                DROP INDEX IF EXISTS "IX_EqModels_Name_Trgm";
                DROP INDEX IF EXISTS "IX_Feedbacks_Subject_Trgm";
                """);
        }
    }
}
