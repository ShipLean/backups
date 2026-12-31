using System.Text;
using ShipLean.Backups.Crypto;

namespace ShipLean.Backups.Tests.Crypto;

// Answers worked out outside the package, with Python's hashlib.pbkdf2_hmac and the cryptography library's AES-GCM, over
// a passphrase that isn't ASCII. Its bytes are the UTF-8 of the text exactly as typed: nothing is normalised or trimmed.
[TestFixture]
public class BackupCipherKnownAnswerTests
{
    // A decomposed a-umlaut beside a composed e-acute, the angstrom sign and the fi ligature (both change under every
    // or some normalisation), Thai, Chinese, a character outside the BMP, and spaces at both ends.
    private const string Passphrase = "  pa\u0308ssphrase caf\u00e9 \u212b \ufb01 \u0e1a\u0e31\u0e19\u0e17\u0e36\u0e01 \u5907\u4efd \U0001f511 ";

    private const string Header = "534c424b0101000927c0000102030405060708090a0b0c0d0e0fa0a1a2a3a4a5a6a70000";

    // The header above, then the one final record holding "known answer".
    private const string File = Header + "010000000cfbfed7ecf2ebf43ff116ea1c0675fdc71da4d17bd5c0f8f60f01e5a8";

    private readonly AesGcmBackupCipher _cipher = new(CipherTestOptions.ShipLean);

    [Test]
    public void DeriveKey_WhenPassphraseIsNotAscii_ShouldMatchTheKnownKey()
    {
        var key = Slbk1Format.DeriveKey(Passphrase, Convert.FromHexString(Header));

        Convert.ToHexStringLower(key).ShouldBe("eb7619cee64ea0b887ea9018fa8bef17ff93f7887fe441d67ac597f25d14be4b");
    }

    [Test]
    public async Task Decrypt_WhenPassphraseIsNotAscii_ShouldOpenTheKnownFile()
    {
        using var output = new MemoryStream();

        await _cipher.DecryptAsync(new MemoryStream(Convert.FromHexString(File)), output, Passphrase, CancellationToken.None);

        Encoding.ASCII.GetString(output.ToArray()).ShouldBe("known answer");
    }

    [TestCase(NormalizationForm.FormC, false)]
    [TestCase(NormalizationForm.FormD, false)]
    [TestCase(NormalizationForm.FormKC, false)]
    [TestCase(null, true)]
    public async Task Decrypt_WhenPassphraseIsNormalisedOrTrimmed_ShouldRefuse(NormalizationForm? form, bool trim)
    {
        var changed = form is { } normalisation ? Passphrase.Normalize(normalisation) : Passphrase;
        changed = trim ? changed.Trim() : changed;
        using var output = new MemoryStream();

        changed.ShouldNotBe(Passphrase);
        var error = await Should.ThrowAsync<BackupDecryptException>(
            () => _cipher.DecryptAsync(new MemoryStream(Convert.FromHexString(File)), output, changed, CancellationToken.None));

        error.Message.ShouldBe("The passphrase is wrong, or the backup file is damaged.");
        output.Length.ShouldBe(0);
    }

    // The messages people read, word for word as ShipLean words them, with the name taken from the options.
    [TestCase("ShipLean", 35, "The file is too short to be a ShipLean backup.")]
    [TestCase("ShipLean", 36, "The file is not a ShipLean backup.")]
    [TestCase("My App", 35, "The file is too short to be a My App backup.")]
    [TestCase("My App", 36, "The file is not a My App backup.")]
    public async Task Decrypt_WhenNotABackup_ShouldNameTheProductOfTheOptions(string displayName, int length, string message)
    {
        var cipher = new AesGcmBackupCipher(new BackupsOptions("my-app", displayName, "MYAPP_BACKUP_"));

        var error = await Should.ThrowAsync<BackupDecryptException>(
            () => cipher.DecryptAsync(new MemoryStream(new byte[length]), new MemoryStream(), Passphrase, CancellationToken.None));

        error.Message.ShouldBe(message);
    }

    [Test]
    public async Task Encrypt_WhenReadByTheSpecReader_ShouldRoundTrip()
    {
        var plain = new byte[Slbk1Spec.MaxRecordLength + 1000];
        new Random(36).NextBytes(plain);
        using var output = new MemoryStream();

        await using (var encryptor = _cipher.OpenEncryptor(output, Passphrase))
        {
            await encryptor.WriteAsync(plain);
        }

        Slbk1Spec.Open(output.ToArray(), Passphrase).ShouldBe(plain);
    }
}
