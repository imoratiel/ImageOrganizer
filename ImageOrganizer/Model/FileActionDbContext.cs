using Microsoft.EntityFrameworkCore;
using System;
using System.Data;
using System.Data.Common;
using System.Collections.Generic;
using System.Text;

namespace ImageOrganizer.Model
{
    public class FileActionDbContext : DbContext
    {
        #region Contructor
        public FileActionDbContext(DbContextOptions<FileActionDbContext> options) : base(options)
        {
            Database.EnsureCreated();
            EnsureBatchIdColumn();
        }
        #endregion
        #region Public properties
        public DbSet<FileAction> FileAction { get; set; }
        #endregion
        #region Overridden method
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<FileAction>().HasData(GetActions());
            base.OnModelCreating(modelBuilder);
        }
        #endregion
        #region Private method
        // No EF migrations: databases created before BatchId existed get the column added in place, keeping their data
        private void EnsureBatchIdColumn()
        {
            DbConnection connection = Database.GetDbConnection();
            bool wasOpen = connection.State == ConnectionState.Open;
            if (!wasOpen)
                connection.Open();
            try
            {
                bool exists = false;
                using (DbCommand command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA table_info(FileAction)";
                    using (DbDataReader reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            if (string.Equals(reader.GetString(1), "BatchId", StringComparison.OrdinalIgnoreCase))
                                exists = true;
                        }
                    }
                }
                if (!exists)
                {
                    using (DbCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "ALTER TABLE FileAction ADD COLUMN BatchId TEXT NULL";
                        command.ExecuteNonQuery();
                    }
                }
            }
            finally
            {
                if (!wasOpen)
                    connection.Close();
            }
        }
        private List<FileAction> GetActions()
        {
            return new List<FileAction>
            {
                
            };
        }
        #endregion

        //using (var db = new BloggingContext())
        //{
        //    // Note: This sample requires the database to be created before running.
        //    logger.Debug($"Database path: {db.DbPath}.");

        //    //// Create
        //    //logger.Debug("Inserting a new blog");
        //    //db.Add(new Blog { Url = "http://blogs.msdn.com/adonet" });
        //    //db.SaveChanges();

        //    //// Read
        //    //logger.Debug("Querying for a blog");
        //    //var blog = db.Blogs
        //    //    .OrderBy(b => b.BlogId)
        //    //    .First();

        //    //// Update
        //    //logger.Debug("Updating the blog and adding a post");
        //    //blog.Url = "https://devblogs.microsoft.com/dotnet";
        //    //blog.Posts.Add(
        //    //    new Post { Title = "Hello World", Content = "I wrote an app using EF Core!" });
        //    //db.SaveChanges();

        //    //// Delete
        //    //logger.Debug("Delete the blog");
        //    //db.Remove(blog);
        //    //db.SaveChanges();
        //}

    }
}
