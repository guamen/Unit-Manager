using FileViewer.Controls;
using FileViewer.Models;

namespace FileViewer.Forms;

internal sealed class ProgramLeftoversDialog : Form
{
    private readonly DataGridView _items = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
        MultiSelect = false, EditMode = DataGridViewEditMode.EditOnEnter, AccessibleName = "Application leftovers"
    };
    private readonly Button _delete = new() { Text = "Delete Selected…", AutoSize = true, Enabled = false };
    internal ProgramLeftover[] SelectedItems { get; private set; } = [];

    public ProgramLeftoversDialog(ProgramLeftover[] items)
    {
        Text = "Review Application Leftovers";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(970, 485);
        MinimumSize = new Size(650, 340);
        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);
        layout.Controls.Add(new Label { Text = "Select the items to permanently delete. Folders include their files and subfolders.",
            AutoSize = true, Margin = new Padding(3, 4, 3, 9) }, 0, 0);

        _items.Columns.AddRange(new DataGridViewCheckBoxColumn { HeaderText = "Delete", Width = 58 },
            new DataGridViewTextBoxColumn { HeaderText = "Program", Width = 150, ReadOnly = true },
            new DataGridViewTextBoxColumn { HeaderText = "Type", Width = 145, ReadOnly = true },
            new DataGridViewTextBoxColumn { HeaderText = "Path or registry key", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, ReadOnly = true });
        foreach (ProgramLeftover item in items)
        {
            DataGridViewRow row = _items.Rows[_items.Rows.Add(false, item.Program.Name, item.Kind, item.Location)];
            row.Tag = item;
            row.Cells[3].ToolTipText = item.Location;
        }
        _items.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_items.IsCurrentCellDirty && _items.CurrentCell is DataGridViewCheckBoxCell)
                _items.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _items.CellValueChanged += (_, _) => _delete.Enabled = CheckedItems().Any();
        layout.Controls.Add(_items, 0, 1);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        var selectAll = new Button { Text = "Select All", AutoSize = true };
        var clear = new Button { Text = "Clear Selection", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        selectAll.Click += (_, _) => SetChecked(true);
        clear.Click += (_, _) => SetChecked(false);
        _delete.Click += DeleteClick;
        actions.Controls.AddRange([selectAll, clear, _delete, close]);
        layout.Controls.Add(actions, 0, 2);
        CancelButton = close;
        WorkspaceTheme.Apply(this);
        WorkspaceTheme.StyleButton(_delete, primary: true);
    }

    private IEnumerable<ProgramLeftover> CheckedItems() => _items.Rows.Cast<DataGridViewRow>()
        .Where(row => row.Cells[0].Value is true).Select(row => (ProgramLeftover)row.Tag!);

    private void SetChecked(bool value)
    {
        _items.EndEdit();
        foreach (DataGridViewRow row in _items.Rows)
            row.Cells[0].Value = value;
    }

    private void DeleteClick(object? sender, EventArgs e)
    {
        _items.EndEdit();
        ProgramLeftover[] selected = CheckedItems().ToArray();
        if (selected.Length == 0 || MessageBox.Show(this, $"Permanently delete {selected.Length:N0} selected item(s)? This can remove app settings and data.",
            "Confirm Leftover Cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        SelectedItems = selected;
        DialogResult = DialogResult.OK;
    }
}
