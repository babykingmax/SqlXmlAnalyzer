using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core;

namespace SqlXmlAnalyzer.Services
{
    internal sealed class DeadlockNodeInteractionBinder
    {
        private readonly Core.Services.DeadlockNodeDragService _dragService;
        private readonly Core.Services.DeadlockGraphSelectionService _selectionService;

        public DeadlockNodeInteractionBinder(
            Core.Services.DeadlockNodeDragService dragService,
            Core.Services.DeadlockGraphSelectionService selectionService)
        {
            _dragService = dragService
                ?? throw new ArgumentNullException(nameof(dragService));
            _selectionService = selectionService
                ?? throw new ArgumentNullException(nameof(selectionService));
        }

        public void Attach(
            FrameworkElement element,
            string nodeId,
            Canvas canvas,
            IDictionary<string, Point> nodePositions,
            IReadOnlyDictionary<string, (string LockType, string ObjectName)> resourceGroupDetails,
            ListView processesList,
            ListView resourcesList,
            Action<string> updateConnections,
            Action? openEvidence = null,
            Action<object>? selectTarget = null)
        {
            ArgumentNullException.ThrowIfNull(element);
            ArgumentNullException.ThrowIfNull(nodeId);
            ArgumentNullException.ThrowIfNull(canvas);
            ArgumentNullException.ThrowIfNull(nodePositions);
            ArgumentNullException.ThrowIfNull(resourceGroupDetails);
            ArgumentNullException.ThrowIfNull(processesList);
            ArgumentNullException.ThrowIfNull(resourcesList);
            ArgumentNullException.ThrowIfNull(updateConnections);

            var pointer = new DeadlockNodePointerInteraction();
            Point lastPosition = default;
            // Capture this render's raw object. Never reinterpret an old node ID in a new event.
            object? target = (object?)_selectionService.FindProcessForNode(nodeId, processesList.ItemsSource?.Cast<DeadlockProcess>())
                ?? _selectionService.FindResourceForNode(nodeId, resourceGroupDetails, resourcesList.ItemsSource?.Cast<LockResource>());
            bool IsCurrent() => target != null && (processesList.Items.Cast<object>().Any(item => ReferenceEquals(item, target)) ||
                resourcesList.Items.Cast<object>().Any(item => ReferenceEquals(item, target)));
            void Select(bool showEvidence)
            {
                if (!IsCurrent()) return;
                if (selectTarget != null) selectTarget(target!);
                else SyncSelection(nodeId, resourceGroupDetails, processesList, resourcesList);
                if (showEvidence) openEvidence?.Invoke();
            }
            element.Focusable = true;
            element.SetResourceReference(FrameworkElement.FocusVisualStyleProperty, "DeadlockNodeFocusStyle");
            System.Windows.Automation.AutomationProperties.SetName(element, target switch
            {
                DeadlockProcess process => Core.ViewModels.DeadlockWorkspaceViewModel.ProcessIdentity(process),
                LockResource resource => $"资源 {resource.Id}，{resource.ObjectName}",
                _ => nodeId
            });
            element.KeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Enter or Key.Space) || e.IsRepeat) return;
                Select(e.Key == Key.Enter);
                e.Handled = true;
            };

            element.MouseLeftButtonDown += (_, e) =>
            {
                if (!IsCurrent()) return;
                element.Focus();
                if (pointer.Press(e.GetPosition(canvas.Parent as IInputElement), e.ClickCount) == DeadlockPointerAction.OpenEvidence)
                {
                    Select(true);
                    e.Handled = true;
                    return;
                }

                lastPosition = e.GetPosition(canvas);
                element.CaptureMouse();
                e.Handled = true;
            };

            element.MouseMove += (_, e) =>
            {
                if (!IsCurrent() || e.LeftButton != MouseButtonState.Pressed ||
                    pointer.Move(e.GetPosition(canvas.Parent as IInputElement), SystemParameters.MinimumHorizontalDragDistance,
                        SystemParameters.MinimumVerticalDragDistance) != DeadlockPointerAction.Drag)
                {
                    return;
                }

                Point currentPosition = e.GetPosition(canvas);
                Point currentNodePosition =
                    _dragService.NormalizeCanvasPosition(
                        Canvas.GetLeft(element),
                        Canvas.GetTop(element));
                Core.Services.DeadlockNodeDragResult dragResult =
                    _dragService.Drag(
                        currentNodePosition,
                        lastPosition,
                        currentPosition);

                Canvas.SetLeft(element, dragResult.Position.X);
                Canvas.SetTop(element, dragResult.Position.Y);
                nodePositions[nodeId] = dragResult.Position;
                lastPosition = dragResult.LastPointer;

                updateConnections(nodeId);
            };

            element.MouseLeftButtonUp += (_, e) =>
            {
                var action = pointer.Release();
                element.ReleaseMouseCapture();
                if (action == DeadlockPointerAction.Select) Select(false);
                e.Handled = true;
            };
            element.LostMouseCapture += (_, _) => pointer.Cancel();
            element.Unloaded += (_, _) => pointer.Cancel();
        }

        private void SyncSelection(
            string nodeId,
            IReadOnlyDictionary<string, (string LockType, string ObjectName)> resourceGroupDetails,
            ListView processesList,
            ListView resourcesList)
        {
            LockResource? resource = _selectionService.FindResourceForNode(
                nodeId,
                resourceGroupDetails,
                resourcesList.ItemsSource?.Cast<LockResource>());
            if (resource != null)
            {
                resourcesList.SelectedItem = resource;
                resourcesList.ScrollIntoView(resource);
            }

            DeadlockProcess? process = _selectionService.FindProcessForNode(
                nodeId,
                processesList.ItemsSource?.Cast<DeadlockProcess>());
            if (process != null)
            {
                processesList.SelectedItem = process;
                processesList.ScrollIntoView(process);
            }
        }
    }
}
