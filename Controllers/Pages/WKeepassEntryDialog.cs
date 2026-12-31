using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using BrowserUI.Common;
using BrowserUI.Controllers.UI;
using BrowserUI.Services;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // مودال إضافة/تعديل ككل حوارات WKeepass (ContentDialog عبر WkDialog):
    // يختفي بالنقر خارجه على الخلفية، وبثيم التطبيق نفسه عبر WkTextBox.
    private async Task WkEdit(string accountId, WKeepassEntry? old)
    {

        var url = WkField("URL", old?.Url ?? "", "https://");
        var title = WkField("Title", old?.Title ?? "");
        var user = WkField("Username", old?.Username ?? "");
        var pass = WkSecret("Password", old?.Password ?? "");
        var totp = WkSecret("TOTP secret or otpauth:// URI", old?.TotpSecret ?? "");
        var notes = WkField("Notes", old?.Notes ?? "", multiline: true);
        var tags = WkField("Tags", old?.Tags ?? "");
        var error = WkError();
        ContentDialog? entryDialog = null;
        var saved = false;

        bool SaveEntry()
        {
            if (title.Text.Trim().Length == 0)
            {
                title.Error = "Title is required.";
                title.FocusInput();
                return false;
            }
            try
            {
                var e = new WKeepassEntry
                {
                    Title = title.Text.Trim(), Url = url.Text.Trim(), Username = user.Text,
                    Password = pass.Text, Notes = notes.Text, Tags = tags.Text.Trim()
                };
                if (old is not null) e.Id = old.Id;
                string secret = totp.Text.Trim();
                if (old is not null && secret == old.TotpSecret)
                {
                    e.TotpSecret = secret;
                    e.TotpDigits = old.TotpDigits; e.TotpPeriod = old.TotpPeriod; e.TotpHash = old.TotpHash;
                }
                else if (secret.Length > 0)
                {
                    var c = TotpGenerator.Parse(secret);
                    // نخزن سر Base32 فقط لا الرابط كاملاً.
                    int at = secret.IndexOf("secret=", StringComparison.OrdinalIgnoreCase);
                    e.TotpSecret = at < 0 ? secret : Uri.UnescapeDataString(secret[(at + 7)..].Split('&')[0]);
                    e.TotpDigits = c.Digits; e.TotpPeriod = c.Period; e.TotpHash = c.Hash;
                }
                _store.SaveWKeepassEntry(accountId, e);
                return true;
            }
            catch (Exception ex) { error.Text = Localizer.T(ex.Message); return false; }
        }

        var okButton = new ButtonMain(Pal, "موافق", false, 40) { Width = 220 };
        okButton.Click += (_, _) =>
        {
            if (!SaveEntry()) return;
            saved = true;
            entryDialog?.Hide();
        };
        var cancelButton = new ButtonMain(Pal, "إلغاء", false, 40) { Width = 220 };
        cancelButton.Click += (_, _) => entryDialog?.Hide();

        var form = new Grid { Width = 480, ColumnSpacing = 16, RowSpacing = 10 };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 7; r++) form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var passCell = new Grid { ColumnSpacing = 12 };
        passCell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        passCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var generate = new ButtonMain(Pal, "Generate password", false, 34);
        generate.Click += (_, _) => pass.Text = PasswordGenerator.Generate();
        generate.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(generate, 1);
        passCell.Children.Add(pass);
        passCell.Children.Add(generate);

        void AddCell(FrameworkElement el, int row, int col, int span = 1)
        {
            Grid.SetRow(el, row);
            Grid.SetColumn(el, col);
            Grid.SetColumnSpan(el, span);
            form.Children.Add(el);
        }
        AddCell(url, 0, 0, 2);
        AddCell(title, 1, 0);
        AddCell(user, 1, 1);
        AddCell(passCell, 2, 0, 2);
        AddCell(totp, 3, 0, 2);
        AddCell(notes, 4, 0, 2);
        AddCell(tags, 5, 0, 2);
        AddCell(error, 6, 0, 2);
        form.PointerMoved += (_, _) => WkTouch(accountId);
        form.KeyDown += (_, _) => WkTouch(accountId);
        Localizer.Apply(form);

        var buttonsBar = new Grid { Width = 480, ColumnSpacing = 16 };
        buttonsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttonsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(okButton, 0);
        buttonsBar.Children.Add(okButton);
        Grid.SetColumn(cancelButton, 1);
        buttonsBar.Children.Add(cancelButton);

        var dialogContent = new Grid { RowSpacing = 12 };
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroll = new ScrollViewer
        {
            Content = form,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 0);
        dialogContent.Children.Add(scroll);
        Grid.SetRow(buttonsBar, 1);
        dialogContent.Children.Add(buttonsBar);

        var dialog = WkDialog(old is null ? "Add entry" : "Edit entry", dialogContent, "OK");
        entryDialog = dialog;
        dialog.PrimaryButtonText = "";
        dialog.CloseButtonText = "";
        dialog.DefaultButton = ContentDialogButton.None;
        dialog.Loaded += (_, _) => url.FocusInput();
        await dialog.ShowAsync();
        if (saved) WkRefresh(accountId);
    }
}
