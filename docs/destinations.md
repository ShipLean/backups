# Destinations

A backup goes to one destination: an S3 bucket or a folder. `BackupDestinationConfig` names the provider (`s3` or `folder`) and holds the settings of that one.

Under the destination:

```
<prefix>database/<product>-<yyyyMMddTHHmmssZ>-<id8>-g<n>.<dump|sqlite|tar>.slbk
<prefix>attachments/g<n>/<key>.slbk
<prefix>versioned/g<n>/<version>/<key>.slbk
```

`database/` holds one object per run; the time is UTC and `g<n>` is the passphrase generation that encrypted it. The other two hold files copied one by one. A folder destination has no prefix. **Test connection** (`ProbeAsync`) writes, reads and deletes `<prefix>.<product>-probe-<id>`.

Treat the destination like the database: private, and open only to people who may read the data.

## S3

```csharp
using ShipLean.Backups;

public static class AmazonDestination
{
    public static BackupDestinationConfig Create(string accessKeyId, string secretKey) => new(
        BackupDestinationConfig.S3Provider,
        new S3DestinationConfig(
            Region: "eu-west-1",
            EndpointUrl: null,
            Bucket: "my-backups",
            Prefix: "myapp/",
            ForcePathStyle: false,
            accessKeyId,
            secretKey));
}
```

The bucket must exist; the package doesn't create it. A prefix is empty or ends in `/`. Leave both keys empty to use the AWS default credentials of the server (an IAM role, environment variables or a profile).

### Permissions

| Permission | Why |
|---|---|
| `s3:PutObject` | Upload backups and files, including multipart uploads, used above 64 MiB. |
| `s3:GetObject` | Test connection reads its object back, and the package checks that an object exists. |
| `s3:DeleteObject` | Remove the test object, old backups and old file copies. |
| `s3:ListBucket` | List objects. Also needed to tell a missing object from a forbidden one. |
| `s3:AbortMultipartUpload` | Clean up a multipart upload that failed part-way. |

With Amazon S3, this policy limits the key to one prefix. Replace `my-backups` and `myapp/`; with no prefix, use `*` in both places.

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": ["s3:PutObject", "s3:GetObject", "s3:DeleteObject", "s3:AbortMultipartUpload"],
      "Resource": "arn:aws:s3:::my-backups/myapp/*"
    },
    {
      "Effect": "Allow",
      "Action": "s3:ListBucket",
      "Resource": "arn:aws:s3:::my-backups",
      "Condition": { "StringLike": { "s3:prefix": "myapp/*" } }
    }
  ]
}
```

Add a lifecycle rule to the bucket that removes unfinished multipart uploads. A server that is killed during an upload can't clean up after itself, and the parts cost money.

### S3-compatible servers

Set `EndpointUrl` to the server's address, such as `http://storage.local:9000`. It must be an absolute `http` or `https` URL with no user name, query or fragment. `Region` is then whatever the server signs with, often `us-east-1`. Set `ForcePathStyle` to `true` unless the server puts the bucket in the host name. The package computes and checks request checksums only when S3 requires them, because some servers reject the AWS SDK's defaults. The package's tests run against RustFS.

### Versioned buckets

In a bucket with versioning, a deleted copy can still be recovered until a lifecycle rule removes old versions. That helps when someone deletes a backup by mistake. But if your app promises to erase a file, tell the people who run it to add that rule.

## Folders

```csharp
using ShipLean.Backups;

public static class ShareDestination
{
    // A folder inside the share, not the mount point /mnt/share.
    public static BackupDestinationConfig Create() => new(
        BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig("/mnt/share/backups"));
}
```

The path is absolute and the folder must exist. The package never creates it, so a share that isn't mounted fails the run instead of filling the local disk.

**Point the setting at a folder inside the share, not at the mount point.** When the share isn't mounted, the mount point stays behind as an empty folder that looks like any other. A folder inside the share is then missing, and the run fails. Also make the mount point read-only for the app while nothing is mounted, so that nothing can be written there.

The package also checks for a missing drive before a run, after the upload and before it records a success. When your run log has a complete backup for this folder since the settings were last saved, but that backup is gone and nothing else is under `database/`, the run fails and nothing is deleted. If the folder was emptied on purpose, save the backup settings again. These checks can't rule out everything:

- A drive that keeps dropping in and out can leave a backup without some of its files, or leave files on the local disk under the mount point.
- A drive that goes away during the first backup after the settings were saved isn't noticed.

About the share and the files on it:

- Symbolic links below the folder are refused, subfolders included. Only the app should be able to write there, on the share's side too: a link swapped in during a write is followed.
- A file ending in `.partial` is a write that isn't finished. The package removes one that was left behind after a day.
- On a share that ignores case, keys that differ only in case collide. Each lookup there reads the folder, which takes about 2 ms in a folder of 500 files.
- Each file is written beside its name, flushed to disk and renamed, so it is whole or not there. The folder entry isn't flushed, so a power cut right after a run can still lose the newest names.
