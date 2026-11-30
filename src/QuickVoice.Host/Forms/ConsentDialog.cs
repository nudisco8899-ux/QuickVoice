using QuickVoice.Core.Models;

namespace QuickVoice.Host.Forms;

/// <summary>
/// §3.6 初回起動時の外部音声送信に関する明示的同意ダイアログ。
/// 同意しない場合はローカル専用モードで開始する。
/// </summary>
public sealed class ConsentDialog : Form
{
    public bool CloudConsentGranted { get; private set; }

    public ConsentDialog(SttProviderKind selectedProvider)
    {
        Text = "QuickVoice - 音声データの取り扱いと同意";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Width = 520;
        Height = 360;
        TopMost = true;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            RowCount = 3,
            ColumnCount = 1
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var title = new Label
        {
            Text = "初回起動の確認：外部音声認識 API の利用について",
            Font = new Font(Font.FontFamily, 11f, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 10)
        };

        var body = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = SystemColors.Window,
            ScrollBars = ScrollBars.Vertical,
            Text =
                $"QuickVoice は高精度・低遅延な短文認識のため、録音した音声（最大30秒・Ogg/Opus圧縮）を外部のクラウド音声認識プロバイダー（現在の既定: {selectedProvider}）へ送信するハイブリッド構成に対応しています。\r\n\r\n" +
                "・音声データや認識テキスト本文は、既定では PC 内のファイルやログに保存しません。\r\n" +
                "・API キーは Windows DPAPI で暗号化して保管します。\r\n" +
                "・月間の推定コストが上限（既定 ¥500）に達した場合やオフライン時は、自動でローカルの whisper.cpp へ切り替わります。\r\n" +
                "・後からトレイメニューや設定画面でいつでも「ローカル専用モード」へ切り替えられます。\r\n\r\n" +
                "外部への音声送信に同意しない場合は、「ローカル専用で開始」を選んでください（外部送信は一切行われません）。"
        };

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Margin = new Padding(0, 12, 0, 0)
        };

        var btnAgree = new Button
        {
            Text = "同意してクラウド＋ローカルで開始",
            AutoSize = true,
            Padding = new Padding(10, 5, 10, 5)
        };
        btnAgree.Click += (_, _) =>
        {
            CloudConsentGranted = true;
            DialogResult = DialogResult.OK;
            Close();
        };

        var btnLocalOnly = new Button
        {
            Text = "同意しない（ローカル専用で開始）",
            AutoSize = true,
            Padding = new Padding(10, 5, 10, 5)
        };
        btnLocalOnly.Click += (_, _) =>
        {
            CloudConsentGranted = false;
            DialogResult = DialogResult.Cancel;
            Close();
        };

        btnPanel.Controls.Add(btnAgree);
        btnPanel.Controls.Add(btnLocalOnly);

        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(body, 0, 1);
        layout.Controls.Add(btnPanel, 0, 2);
        Controls.Add(layout);

        AcceptButton = btnAgree;
        CancelButton = btnLocalOnly;
    }
}
