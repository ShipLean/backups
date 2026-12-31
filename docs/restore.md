# Restore guide

Copy this page into your app's docs. Replace `myapp` with your app's image and product name, `MYAPP_BACKUP_` with its settings prefix and `MYAPP_FILES_ROOT` with the settings of its file store, and delete the parts your app doesn't use.

This guide gets you from a backup to a running app on a new server.

## What you need

| You need | Without it |
|---|---|
| The passphrase that encrypted the backup | Nothing in the backup can be read. Nobody can recover it for you. |
| Every older passphrase still used by a file copy | The files copied under that passphrase are lost. |
| Read access to the bucket or folder | There is nothing to restore. |
| The app's image, at the version that made the backup or newer | You can't decrypt with the app's commands. [The file format](backup-file-format.md) is public, so someone can still write a reader. |
| `pg_restore` at least as new as the `pg_dump` that made the backup (Postgres only) | `pg_restore` refuses the file. |
| The app's environment variables and compose file | They aren't in the backup. Set the app up again by hand. |

Files that were never in the backup are lost with the server: logs, anything left out by the app's settings, and files that the app keeps in S3 (turn on versioning for that bucket).

## 1. Stop the app

Nothing should write to the database or the files while you restore.

## 2. Download the whole destination

Keep the folders as they are: they tell `restore-blobs` which copy of a file is the newest. For S3, with your bucket, prefix and, for an S3-compatible server, its endpoint:

```sh
aws s3 sync s3://my-backups/myapp/ backup/ --endpoint-url http://storage.local:9000
```

For a folder destination, mount the share and copy it:

```sh
mkdir -p backup && cp -a /mnt/share/backups/. backup/
```

The files in a folder destination are readable only by the user the app runs as, so you may need `sudo` or that user to copy them.

You should now have `backup/database/`, and `backup/attachments/` or `backup/versioned/` if files were copied one by one. If `database/` is missing, you are looking at the wrong prefix or folder, or there is no backup.

## 3. Pick the backup

```sh
ls backup/database
```

A name looks like `myapp-20260105T020000Z-1a2b3c4d-g2.dump.slbk`. The time is UTC, so the last name is the newest. `g2` means passphrase generation 2: use the passphrase that was current then. `.dump` is Postgres, `.sqlite` is SQLite and `.tar` is an archive that holds the database together with folders or files.

The newest backup may be one whose file copy failed. Its database is good; some files may be missing from the destination.

## 4. Decrypt it

Set the passphrase without typing it into your shell history:

```sh
read -rs MYAPP_BACKUP_PASSPHRASE && export MYAPP_BACKUP_PASSPHRASE
mkdir -p restore
```

Then run the app's image on the downloaded file. The image's entry point must be the app, so that the words after the image name are its arguments. Replace the file name with yours:

```sh
docker run --rm --user "$(id -u):$(id -g)" -v "$PWD:/work" -e MYAPP_BACKUP_PASSPHRASE myapp \
  decrypt-backup --in /work/backup/database/myapp-20260105T020000Z-1a2b3c4d-g2.dump.slbk --out /work/restore/database.dump
```

For SQLite, give `--out /work/restore/database.sqlite`, and for an archive `--out /work/restore/backup.tar`. The command never overwrites a file. If it says the passphrase is wrong or the file damaged, the two look the same: check the `g` number, or download the file again.

For an archive, unpack it:

```sh
tar -xf restore/backup.tar -C restore
```

`tar` may warn `Ignoring unknown extended header keyword 'BACKUP.contentType'`. That is expected. You get `restore/database.dump` or `restore/database.sqlite`, `restore/folders/<name>/` for each folder, and `restore/files/` if the app puts its files in the archive. Copy each folder back to where the app reads it, with the owner and permissions the app needs. Without a key folder, anything it encrypted, such as stored secrets or sign-in cookies, can't be read any more.

## 5. Restore the database

**Postgres.** Restore into a new, empty database, so that nothing old is left in it. With `PGHOST`, `PGUSER` and `PGPASSWORD` set for the new server:

```sh
createdb myapp
pg_restore --no-owner --no-privileges --exit-on-error -d myapp restore/database.dump
```

The dump has no owners or grants, so everything belongs to the user you restore as. Restore as the user the app connects with. Tables whose rows the app leaves out of backups come back empty. Point the app at this database directly, or through PgBouncer in session mode: a lock behind a transaction pooler doesn't hold.

**SQLite.** Move the old database, with its `-wal` and `-shm` files if there are any, out of the way. Then put the copy in its place, with the owner the app needs:

```sh
mkdir -p /data/old && mv /data/app.db* /data/old/
cp restore/database.sqlite /data/app.db
sqlite3 /data/app.db "PRAGMA integrity_check"
```

The last command prints `ok`. On a new server there is nothing to move, so skip the first line. Rows that pointed at rows left out of backups point at nothing now.

## 6. Restore the files

`restore-blobs` puts files into the app's file store, which it finds from the same settings as the app. It skips files that are in the store already. Run it as the user the app runs as (`--user`), so that the app can read what it writes.

The files you get back are the newest copy of each, not the files as they were when the database was backed up.

**Files copied one by one.** Run it on the whole downloaded folder. Here `MYAPP_FILES_ROOT` stands for your store's settings:

```sh
docker run --rm --user "$(id -u):$(id -g)" -v "$PWD:/work" -v /data/files:/data/files \
  -e MYAPP_BACKUP_PASSPHRASE -e MYAPP_FILES_ROOT=/data/files myapp restore-blobs --in /work/backup
```

It leaves the database dumps in the folder alone. It ends with a line such as `Restored 120, skipped 0 (already in the store; not checked for being older), failed 0.` and exit code 0.

If the passphrase changed at some point, the folder holds copies from several generations. Run the same command once for each passphrase, in any order: set `MYAPP_BACKUP_PASSPHRASE` again and repeat. Files of the other generations are counted as failed in every run, so **no run exits with 0**. That is expected. You are done when every generation has had its run and the only failures left are files of other generations. In a run, a message that names a file with that run's own `g` number is a real failure. An older copy of a file is not restored while its newer copy in the folder fails, so it can appear as `not restored, because the newer copy ... failed` until you have run that newer generation's passphrase. If the newer copy is damaged and you can't download a good one, take it out of the folder and run that older copy's generation again.

After any other failure, fix what is printed and run the same command again. Don't add or remove `--overwrite` between runs: without it, a file that an earlier `--overwrite` run didn't get to replace is skipped and stays old. `--overwrite` is for replacing files that are in the store on purpose, newer ones included.

A damaged file: download it again and run the command again.

**Files in the archive.** Give `restore-blobs` the archive itself, still encrypted:

```sh
docker run --rm --user "$(id -u):$(id -g)" -v "$PWD:/work" -v /data/files:/data/files \
  -e MYAPP_BACKUP_PASSPHRASE -e MYAPP_FILES_ROOT=/data/files myapp \
  restore-blobs --in /work/backup/database/myapp-20260105T020000Z-1a2b3c4d-g2.tar.slbk
```

It restores the files only. The database and folders come from step 4.

## 7. Start the app and check

Start the app with the same settings as before. Sign in and open a few records that have files. Check the backup settings page: if the app can't read its saved passphrase or secret key, because the key that encrypted them is gone, enter them again.

The run that made your backup was still going when the database was copied, so the history shows it as running. The app marks it abandoned once it has started.

**If you restored a database from before the last passphrase change,** the app's generation number has gone back, and the destination already holds file copies under higher numbers. Before you set a new passphrase, make sure the app gives it a `g` number higher than any in the destination, or point the app at a new, empty prefix or folder. Otherwise the app takes the old copies for copies under the new passphrase and doesn't copy those files again.

Run **Back up now**. Then delete the `restore/` folder, which holds your data unencrypted.

```sh
unset MYAPP_BACKUP_PASSPHRASE
rm -r restore
```
